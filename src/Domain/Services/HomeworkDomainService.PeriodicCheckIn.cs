using Exercita.Domain.Models;
using Microsoft.Extensions.Logging;

namespace Exercita.Domain.Services;

public partial class HomeworkDomainService
{
    /// <summary>Highest completion rate a fully submitted task can reach.</summary>
    private const double MaximumCompletionRate = 1d;

    /// <summary>Decimal places kept in the reported completion rate.</summary>
    private const int CompletionRateDecimalPlaces = 4;

    private static DateOnly CheckInWindowEnd(DateOnly start, int periodDays)
    {
        var end = (long)start.DayNumber + periodDays - 1;
        if (end < DateOnly.MinValue.DayNumber || end > DateOnly.MaxValue.DayNumber)
            throw new HomeworkValidationException("HOMEWORK_INVALID_DATE", "Check-in window is outside the supported calendar");
        return DateOnly.FromDayNumber((int)end);
    }

    public async Task<List<Guid>> CreatePeriodicTaskAsync(
        List<string> studentIds, Guid teacherId, int subject,
        string? title, int periodDays, DateOnly startDate, string? assignmentInstructions = null,
        Guid? homeworkId = null, List<HomeworkAttachmentModel>? attachments = null,
        CancellationToken cancellationToken = default)
    {
        var distinctStudentIds = NormalizeStudentIds(studentIds);
        if (distinctStudentIds.Count == 0)
            throw new HomeworkValidationException("HOMEWORK_STUDENT_IDS_REQUIRED", "Student IDs cannot be empty");

        if (distinctStudentIds.Count > 1)
            throw new HomeworkValidationException("HOMEWORK_SINGLE_STUDENT_REQUIRED", "Homework must be assigned to exactly one student");

        if (periodDays <= 0)
            throw new HomeworkValidationException("HOMEWORK_INVALID_PERIOD_DAYS", "Period days must be positive");

        if (startDate == default)
            throw new HomeworkValidationException("HOMEWORK_INVALID_DATE", "Start date is invalid");

        if (!SubjectRange.IsValid(subject))
            throw new HomeworkValidationException("HOMEWORK_INVALID_SUBJECT", $"Subject value invalid (valid: {SubjectRange.MinSubject}-{SubjectRange.MaxSubject})");

        CheckInWindowEnd(startDate, periodDays);

        var normalizedInstructions = NormalizeInstructions(assignmentInstructions);

        // Retain batch metadata for the existing task and historical progress queries.
        var studentId = distinctStudentIds[0];
        var homework = new HomeworkModel
        {
            Id = homeworkId ?? Guid.NewGuid(),
            StudentId = studentId,
            Subject = subject,
            Title = title,
            AssignmentInstructions = normalizedInstructions,
            Status = (int)HomeworkStatus.Pending,
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = periodDays,
            StartDate = startDate,
            TeacherId = teacherId,
            BatchId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow
        };

        var normalizedAttachments = ValidateAttachments(homework, attachments);
        await CheckAttachmentsAsync(normalizedAttachments, cancellationToken);
        await _homework.AddAsync(homework, cancellationToken);
        if (normalizedAttachments.Count > 0)
            await AttachmentRepository.ReplaceAsync(homework, normalizedAttachments, cancellationToken);

        _logger.LogInformation(
            "PeriodicCheckIn homework created: Id={HomeworkId}, Student={StudentId}, Teacher={TeacherId}, Batch={BatchId}, Days={PeriodDays}",
            homework.Id, studentId, teacherId, homework.BatchId, periodDays);

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return new List<Guid> { homework.Id };
    }

    public async Task<CalendarViewModel> GetCalendarAsync(Guid homeworkId, Guid studentId,
        CancellationToken cancellationToken = default)
    {
        var homework = await GetCheckInAsync(homeworkId, cancellationToken);

        EnsureStudentOwnsTask(homework, studentId);

        return await BuildCalendarAsync(homework, studentId, cancellationToken);
    }

    /// <summary>
    /// Returns one student's check-in calendar for a teacher who manages the student, so the teacher
    /// can review the images the student uploaded on each day.
    ///
    /// <paramref name="homeworkId"/> is the batch's representative Homework row (the identifier the
    /// teacher task list hands out). PeriodicCheckIn stores one Homework row per student, so the
    /// requested student's own row is resolved within the batch before the calendar is built.
    /// </summary>
    public async Task<CalendarViewModel> GetStudentCalendarForTeacherAsync(
        Guid homeworkId, Guid studentId, CancellationToken cancellationToken = default)
    {
        var studentHomework = await FindStudentCheckInAsync(homeworkId, studentId, cancellationToken);
        if (studentHomework == null)
            throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "Student is not assigned to this task");

        return await BuildCalendarAsync(studentHomework, studentId, cancellationToken);
    }

    /// <summary>
    /// Builds the day-by-day view over a PeriodicCheckIn task window. Days without a submission
    /// are reported as absent so both the student and the teacher see the same window shape.
    /// </summary>
    private async Task<CalendarViewModel> BuildCalendarAsync(HomeworkModel homework, Guid studentId,
        CancellationToken cancellationToken)
    {
        var submissions = await _dailySubmissions.GetByHomeworkAndStudentAsync(homework.Id, studentId, cancellationToken);
        var submissionMap = submissions.ToDictionary(s => s.SubDate);
        var states = await ReservationsAsync(submissions.SelectMany(s => s.ImagePaths).ToList(), cancellationToken);

        var startDate = homework.StartDate ?? DateOnly.FromDateTime(DateTimeOffset.UtcNow.Date);
        var periodDays = homework.PeriodDays ?? 0;
        var windowEnd = CheckInWindowEnd(startDate, periodDays);

        var entries = new List<CalendarDayEntry>();
        for (var offset = 0; offset < periodDays; offset++)
        {
            var date = startDate.AddDays(offset);
            var entry = new CalendarDayEntry { Date = date };

            if (submissionMap.TryGetValue(date, out var sub))
            {
                entry.Status = sub.Status;
                entry.ImageCount = sub.ImagePaths.Count;
                entry.ImagePaths = new List<string>(sub.ImagePaths);
                entry.FailedPositions = Failures(entry.ImagePaths, states);
                entry.ImagesPending = entry.ImagePaths.Any(p => states.TryGetValue(p, out var failed) && !failed);
            }
            else
            {
                entry.Status = SubmissionStatusConstants.Absent;
                entry.ImageCount = 0;
            }

            entries.Add(entry);
        }

        return new CalendarViewModel
        {
            RequiredDays = periodDays,
            WindowStart = startDate,
            WindowEnd = windowEnd,
            Submissions = entries
        };
    }

    public async Task<HomeworkDailySubmissionModel> DailySubmitAsync(
        Guid homeworkId, Guid studentId, DateOnly subDate, List<string> imagePaths, int timezoneOffsetMinutes,
        CancellationToken cancellationToken = default)
    {
        var homework = await GetCheckInAsync(homeworkId, cancellationToken);

        EnsureStudentOwnsTask(homework, studentId);

        var startDate = homework.StartDate ?? DateOnly.FromDateTime(DateTimeOffset.UtcNow.Date);
        var periodDays = homework.PeriodDays ?? 0;
        var windowEnd = CheckInWindowEnd(startDate, periodDays);

        if (subDate < startDate || subDate > windowEnd)
            throw new HomeworkValidationException("HOMEWORK_OUT_OF_RANGE", "Submission date is out of task range");

        // Validate subDate equals today in user's local timezone.
        // timezoneOffsetMinutes: minutes to add to UTC to get local time (positive east of UTC).
        var userLocalNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromMinutes(timezoneOffsetMinutes));
        var userToday = DateOnly.FromDateTime(userLocalNow.Date);
        if (subDate != userToday)
            throw new HomeworkValidationException("HOMEWORK_NOT_TODAY", "Can only submit for today");

        // Only images that Student promoted for this homework and student may be stored (ADR-0005).
        // The check also applies to same-day overwrites; existing rows are never rewritten here.
        if (imagePaths.Any(path => !IsPromotedDailyImagePath(path, homeworkId, studentId)))
            throw new HomeworkValidationException("HOMEWORK_INVALID_IMAGE_PATH", "Check-in image path is invalid");

        // Serialize the first submit for one day so a double tap reads the committed row on retry
        // and takes the idempotent overwrite path instead of hitting the unique index.
        await _unitOfWork.LockDailySubmissionAsync(homeworkId, studentId, subDate, cancellationToken);
        var existing = await _dailySubmissions.GetAsync(homeworkId, studentId, subDate, cancellationToken);

        var days = await _dailySubmissions.GetByHomeworkAndStudentAsync(homeworkId, studentId, cancellationToken);
        // A repair sends only new parts. Retrying those exact part IDs must not
        // replace the full day with the repaired subset after the first commit.
        var replayedParts = existing != null && imagePaths.Count > 0 &&
            imagePaths.Count < existing.ImagePaths.Count &&
            imagePaths.All(path => existing.ImagePaths.Contains(path, StringComparer.OrdinalIgnoreCase));
        imagePaths = await CheckPhotosAsync(imagePaths, existing?.ImagePaths ?? [],
            days.Where(day => day.SubDate != subDate && day.Status == SubmissionStatusConstants.Submitted).ToList(),
            cancellationToken);
        if (existing != null)
        {
            if (existing.Status == SubmissionStatusConstants.Submitted &&
                (replayedParts || existing.ImagePaths.SequenceEqual(imagePaths, StringComparer.OrdinalIgnoreCase)))
            {
                // Complete the lock transaction without writing a new submission.
                await _unitOfWork.SaveChangesAsync(cancellationToken);
                return existing;
            }

            var failed = Failures(existing.ImagePaths, await ReservationsAsync(existing.ImagePaths, cancellationToken));
            if (failed.Length == 0) existing.SubmittedAt = DateTimeOffset.UtcNow;
            else
            {
                if (imagePaths.Count != failed.Length || imagePaths.Any(p => existing.ImagePaths.Contains(p)))
                    throw new HomeworkValidationException("HOMEWORK_INVALID_PHOTO", $"请按原顺序更换第 {string.Join("、", failed)} 张图片");
                await _uploads!.ReleaseFailedAsync(failed.Select(i => existing.ImagePaths[i - 1]).ToArray(), cancellationToken);
                var repaired = existing.ImagePaths.ToList();
                for (int i = 0; i < failed.Length; i++) repaired[failed[i] - 1] = imagePaths[i];
                imagePaths = repaired;
            }
            existing.ImagePaths = imagePaths;
            existing.Status = SubmissionStatusConstants.Submitted;
            await _dailySubmissions.UpdateAsync(existing, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "DailySubmit upsert: Homework={HomeworkId}, Student={StudentId}, Date={SubDate}",
                homeworkId, studentId, subDate);
            return existing;
        }

        var submission = new HomeworkDailySubmissionModel
        {
            Id = Guid.NewGuid(),
            HomeworkId = homeworkId,
            StudentId = studentId,
            SubDate = subDate,
            ImagePaths = imagePaths,
            Status = SubmissionStatusConstants.Submitted,
            SubmittedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await _dailySubmissions.AddAsync(submission, cancellationToken);

        // Update homework status to Submitted on first daily submit
        if (homework.Status == (int)HomeworkStatus.Pending)
        {
            homework.Status = (int)HomeworkStatus.Submitted;
            homework.UpdatedAt = DateTimeOffset.UtcNow;
            await _homework.UpdateAsync(homework, cancellationToken);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "DailySubmit created: Homework={HomeworkId}, Student={StudentId}, Date={SubDate}",
            homeworkId, studentId, subDate);
        return submission;
    }

    public async Task<List<StudentProgressModel>> GetStudentProgressAsync(
        Guid homeworkId, Guid studentId, CancellationToken cancellationToken = default)
    {
        var studentHomework = await FindStudentCheckInAsync(homeworkId, studentId, cancellationToken);
        if (studentHomework == null)
            throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "Homework not found");

        var submissions = await _dailySubmissions.GetByHomeworkAndStudentAsync(
            studentHomework.Id, studentId, cancellationToken);
        return [SummarizeProgress(studentId, studentHomework.PeriodDays ?? 0, submissions)];
    }

    private async Task<HomeworkModel?> FindStudentCheckInAsync(Guid homeworkId, Guid studentId,
        CancellationToken cancellationToken)
    {
        var homework = await GetCheckInAsync(homeworkId, cancellationToken);
        // The repository scopes legacy batches by creator and task configuration.
        var siblings = await _homework.GetSiblingsByBatchAsync(homework, cancellationToken);
        return siblings.FirstOrDefault(h =>
            Guid.TryParse(h.StudentId, out var siblingStudentId) && siblingStudentId == studentId);
    }

    private static StudentProgressModel SummarizeProgress(
        Guid studentId, int periodDays, IEnumerable<HomeworkDailySubmissionModel> submissions)
    {
        var submitted = submissions.Where(s => s.Status == SubmissionStatusConstants.Submitted).ToList();
        var actualDays = submitted.Select(s => s.SubDate).Distinct().Count();

        return new StudentProgressModel
        {
            StudentId = studentId.ToString(),
            ActualDays = actualDays,
            RequiredDays = periodDays,
            CompletionRate = periodDays > 0
                ? Math.Round(Math.Min((double)actualDays / periodDays, MaximumCompletionRate), CompletionRateDecimalPlaces)
                : 0,
            LastSubmittedOn = submitted
                .Where(s => s.SubmittedAt.HasValue)
                .Max(s => (DateOnly?)s.SubDate)
        };
    }

    private static List<string> NormalizeStudentIds(IEnumerable<string>? studentIds)
    {
        var result = new List<string>();
        if (studentIds == null)
            return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var studentId in studentIds)
        {
            if (string.IsNullOrWhiteSpace(studentId))
                continue;

            var normalizedStudentId = studentId.Trim();
            if (seen.Add(normalizedStudentId))
                result.Add(normalizedStudentId);
        }

        return result;
    }

    /// <summary>
    /// Returns true only for <c>uploads/homework/{homeworkId}/{studentId}/{32 hex}.jpg</c>, the exact
    /// layout Student writes when it promotes a staged image. Comparison ignores case, like the
    /// one-time submission prefix check; nested, staging and foreign paths are rejected.
    /// </summary>
    private static bool IsPromotedDailyImagePath(string? path, Guid homeworkId, Guid studentId)
    {
        const int partIdLength = 32;
        const string suffix = ".jpg";
        if (path == null)
            return false;

        var prefix = $"uploads/homework/{homeworkId:D}/{studentId:D}/";
        if (path.Length != prefix.Length + partIdLength + suffix.Length
            || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return false;

        for (var index = prefix.Length; index < prefix.Length + partIdLength; index++)
        {
            if (!Uri.IsHexDigit(path[index]))
                return false;
        }

        return true;
    }

    private static void EnsureStudentOwnsTask(HomeworkModel homework, Guid requestStudentId)
    {
        if (!Guid.TryParse(homework.StudentId, out var ownerStudentId)
            || ownerStudentId != requestStudentId)
        {
            throw new HomeworkValidationException(
                "HOMEWORK_NOT_OWNER",
                "Student is not the owner of this homework");
        }
    }

    private async Task<HomeworkModel> GetCheckInAsync(Guid homeworkId, CancellationToken cancellationToken)
    {
        var homework = await _homework.GetByIdAsync(homeworkId, cancellationToken);
        if (homework == null)
            throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "Homework not found");

        if (homework.HomeworkType != HomeworkTypeConstants.PeriodicCheckIn)
            throw new HomeworkValidationException("HOMEWORK_NOT_PERIODIC", "Homework is not PeriodicCheckIn type");

        return homework;
    }
}
