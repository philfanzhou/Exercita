using Exercita.Domain.Models;
using Microsoft.Extensions.Logging;

namespace Exercita.Domain.Services;

public partial class HomeworkDomainService
{
    public async Task<List<Guid>> CreatePeriodicTaskAsync(
        List<string> studentIds, Guid teacherId, int subject,
        string? title, int periodDays, DateOnly startDate, string? assignmentInstructions = null,
        Guid? homeworkId = null, List<HomeworkAttachmentModel>? attachments = null)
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

        if (subject < 0 || subject > 9)
            throw new HomeworkValidationException("HOMEWORK_INVALID_SUBJECT", "Subject value invalid (valid: 0-9)");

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
        await _homework.AddAsync(homework);
        if (normalizedAttachments.Count > 0)
            await AttachmentRepository.ReplaceAsync(homework, normalizedAttachments);

        _logger.LogInformation(
            "PeriodicCheckIn homework created: Id={HomeworkId}, Student={StudentId}, Teacher={TeacherId}, Batch={BatchId}, Days={PeriodDays}",
            homework.Id, studentId, teacherId, homework.BatchId, periodDays);

        await _unitOfWork.SaveChangesAsync();
        return new List<Guid> { homework.Id };
    }

    public async Task<CalendarViewModel> GetCalendarAsync(Guid homeworkId, Guid studentId)
    {
        var homework = await GetCheckInAsync(homeworkId);

        EnsureStudentOwnsTask(homework, studentId);

        return await BuildCalendarAsync(homework, studentId);
    }

    /// <summary>
    /// Returns one student's check-in calendar for the teacher who owns the task, so the teacher
    /// can review the images the student uploaded on each day.
    ///
    /// <paramref name="homeworkId"/> is the batch's representative Homework row (the identifier the
    /// teacher task list hands out). PeriodicCheckIn stores one Homework row per student, so the
    /// requested student's own row is resolved within the batch before the calendar is built.
    /// </summary>
    public async Task<CalendarViewModel> GetStudentCalendarForTeacherAsync(
        Guid homeworkId, Guid studentId)
    {
        var homework = await GetCheckInAsync(homeworkId);

        // Teacher Portal already verified that the caller manages the requested student.
        // The task creator therefore does not participate in this read authorization.
        var siblings = await _homework.GetSiblingsByBatchAsync(homework);
        var studentHomework = siblings.FirstOrDefault(h =>
            Guid.TryParse(h.StudentId, out var siblingStudentId) && siblingStudentId == studentId);

        if (studentHomework == null)
            throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "Student is not assigned to this task");

        // The repository keeps legacy batches scoped by creator and task configuration, so this
        // lookup cannot merge unrelated legacy assignments that happen to share a title and dates.
        return await BuildCalendarAsync(studentHomework, studentId);
    }

    /// <summary>
    /// Builds the day-by-day view over a PeriodicCheckIn task window. Days without a submission
    /// are reported as absent so both the student and the teacher see the same window shape.
    /// </summary>
    private async Task<CalendarViewModel> BuildCalendarAsync(HomeworkModel homework, Guid studentId)
    {
        var submissions = await _dailySubmissions.GetByHomeworkAndStudentAsync(homework.Id, studentId);
        var submissionMap = submissions.ToDictionary(s => s.SubDate);

        var startDate = homework.StartDate ?? DateOnly.FromDateTime(DateTimeOffset.UtcNow.Date);
        var periodDays = homework.PeriodDays ?? 0;
        var windowEnd = startDate.AddDays(periodDays - 1);

        var entries = new List<CalendarDayEntry>();
        for (var date = startDate; date <= windowEnd; date = date.AddDays(1))
        {
            var entry = new CalendarDayEntry { Date = date };

            if (submissionMap.TryGetValue(date, out var sub))
            {
                entry.Status = sub.Status;
                entry.ImageCount = sub.ImagePaths.Count;
                entry.ImagePaths = new List<string>(sub.ImagePaths);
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
        Guid homeworkId, Guid studentId, DateOnly subDate, List<string> imagePaths, int timezoneOffsetMinutes)
    {
        var homework = await GetCheckInAsync(homeworkId);

        EnsureStudentOwnsTask(homework, studentId);

        var startDate = homework.StartDate ?? DateOnly.FromDateTime(DateTimeOffset.UtcNow.Date);
        var periodDays = homework.PeriodDays ?? 0;
        var windowEnd = startDate.AddDays(periodDays - 1);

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

        var existing = await _dailySubmissions.GetAsync(homeworkId, studentId, subDate);

        if (existing != null)
        {
            // Idempotent upsert: overwrite image_paths and update timestamp
            existing.ImagePaths = imagePaths;
            existing.SubmittedAt = DateTimeOffset.UtcNow;
            existing.Status = SubmissionStatusConstants.Submitted;
            await _dailySubmissions.UpdateAsync(existing);
            await _unitOfWork.SaveChangesAsync();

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

        await _dailySubmissions.AddAsync(submission);

        // Update homework status to Submitted on first daily submit
        if (homework.Status == (int)HomeworkStatus.Pending)
        {
            homework.Status = (int)HomeworkStatus.Submitted;
            homework.UpdatedAt = DateTimeOffset.UtcNow;
            await _homework.UpdateAsync(homework);
        }

        await _unitOfWork.SaveChangesAsync();

        _logger.LogInformation(
            "DailySubmit created: Homework={HomeworkId}, Student={StudentId}, Date={SubDate}",
            homeworkId, studentId, subDate);
        return submission;
    }

    public async Task<List<StudentProgressModel>> GetStudentsProgressAsync(Guid homeworkId, Guid teacherId)
    {
        var homework = await GetCheckInAsync(homeworkId);

        // PeriodicCheckIn stores one Homework row per student and aggregates the complete batch.
        // BatchId is preferred; legacy rows use the full task configuration signature.
        var siblings = await _homework.GetSiblingsByBatchAsync(homework);
        var siblingHomeworkIds = siblings.Select(h => h.Id).Distinct().ToList();

        var submissions = await _dailySubmissions.GetByHomeworkIdsAsync(siblingHomeworkIds);
        var submissionsByStudent = submissions.ToLookup(s => s.StudentId);

        var periodDays = homework.PeriodDays ?? 0;
        var result = new List<StudentProgressModel>();
        var seenStudentIds = new HashSet<Guid>();

        foreach (var sibling in siblings)
        {
            if (!Guid.TryParse(sibling.StudentId, out var studentGuid)
                || !seenStudentIds.Add(studentGuid))
                continue;

            result.Add(SummarizeProgress(studentGuid, periodDays, submissionsByStudent[studentGuid]));
        }

        return result;
    }

    public async Task<List<StudentProgressModel>> GetStudentProgressAsync(
        Guid homeworkId, Guid studentId)
    {
        var homework = await GetCheckInAsync(homeworkId);

        var siblings = await _homework.GetSiblingsByBatchAsync(homework);
        var studentHomework = siblings.FirstOrDefault(h =>
            Guid.TryParse(h.StudentId, out var siblingStudentId) && siblingStudentId == studentId);
        if (studentHomework == null)
            throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "Homework not found");

        var submissions = await _dailySubmissions.GetByHomeworkAndStudentAsync(
            studentHomework.Id, studentId);
        return [SummarizeProgress(studentId, studentHomework.PeriodDays ?? 0, submissions)];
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
            CompletionRate = periodDays > 0 ? Math.Round(Math.Min((double)actualDays / periodDays, 1d), 4) : 0,
            LastSubmittedOn = submitted
                .Where(s => s.SubmittedAt.HasValue)
                .OrderByDescending(s => s.SubDate)
                .Select(s => s.SubDate)
                .FirstOrDefault()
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

    /// <summary>
    /// Lists PeriodicCheckIn batches for the teacher ID injected by the trusted BFF.
    /// </summary>
    public async Task<(List<PeriodicBatchSummaryModel> Items, int TotalCount)> GetTeacherPeriodicTasksAsync(
        Guid teacherId, int subject, int page, int size)
    {
        if (page <= 0) page = 1;
        if (size <= 0) size = 20;
        if (size > 100) size = 100;

        return await _homework.GetPeriodicBatchesByTeacherAsync(teacherId, subject, page, size);
    }

    private async Task<HomeworkModel> GetCheckInAsync(Guid homeworkId)
    {
        var homework = await _homework.GetByIdAsync(homeworkId);
        if (homework == null)
            throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "Homework not found");

        if (homework.HomeworkType != HomeworkTypeConstants.PeriodicCheckIn)
            throw new HomeworkValidationException("HOMEWORK_NOT_PERIODIC", "Homework is not PeriodicCheckIn type");

        return homework;
    }
}
