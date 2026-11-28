using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;

namespace Exercita.Domain.Services;

/// <summary>
/// Structured domain exception for Homework. Carries a stable <see cref="ErrorCode"/>
/// (HOMEWORK_* series, see 02-SPEC §3) so endpoints never need to parse <see cref="Exception.Message"/>
/// to decide the HTTP status code.
/// </summary>
public class HomeworkValidationException : Exception
{
    public string ErrorCode { get; }

    public HomeworkValidationException(string message)
        : base(message)
    {
        ErrorCode = "HOMEWORK_VALIDATION_ERROR";
    }

    public HomeworkValidationException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }
}

public partial class HomeworkDomainService
{
    private const int MaxSubmissionImageCount = 9;
    private const int MaxHomeworkImageCount = 30;
    private const int MaxAssignmentInstructionsLength = 2000;
    private const decimal DefaultMaxScore = 100m;
    private const decimal MaximumAllowedScore = 10_000m;

    private readonly IHomeworkRepository _homeworkRepository;
    private readonly IHomeworkDetailRepository _homeworkDetailRepository;
    private readonly IHomeworkProcessLogRepository _processLogRepository;
    private readonly IHomeworkDailySubmissionRepository _dailySubmissionRepository;
    private readonly IHomeworkAnnotationRepository? _annotationRepository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<HomeworkDomainService> _logger;

    public HomeworkDomainService(
        IHomeworkRepository homeworkRepository,
        IHomeworkDetailRepository homeworkDetailRepository,
        IHomeworkProcessLogRepository processLogRepository,
        IHomeworkDailySubmissionRepository dailySubmissionRepository,
        IUnitOfWork unitOfWork,
        ILogger<HomeworkDomainService> logger)
        : this(homeworkRepository, homeworkDetailRepository, processLogRepository,
            dailySubmissionRepository, unitOfWork, logger, null)
    {
    }

    public HomeworkDomainService(
        IHomeworkRepository homeworkRepository,
        IHomeworkDetailRepository homeworkDetailRepository,
        IHomeworkProcessLogRepository processLogRepository,
        IHomeworkDailySubmissionRepository dailySubmissionRepository,
        IUnitOfWork unitOfWork,
        ILogger<HomeworkDomainService> logger,
        IHomeworkAnnotationRepository? annotationRepository,
        IHomeworkAttachmentRepository? attachmentRepository = null,
        IHomeworkImageCleaner? imageCleaner = null)
    {
        _homeworkRepository = homeworkRepository;
        _homeworkDetailRepository = homeworkDetailRepository;
        _processLogRepository = processLogRepository;
        _dailySubmissionRepository = dailySubmissionRepository;
        _unitOfWork = unitOfWork;
        _logger = logger;
        _annotationRepository = annotationRepository;
        _attachmentRepository = attachmentRepository;
        _imageCleaner = imageCleaner;
    }

    public async Task<List<HomeworkAnnotationModel>> GetAnnotationsAsync(Guid homeworkId)
    {
        if (_annotationRepository == null) return new List<HomeworkAnnotationModel>();
        return await _annotationRepository.GetByHomeworkIdAsync(homeworkId);
    }

    public async Task<HomeworkAnnotationModel> SaveAnnotationAsync(
        Guid homeworkId,
        string sourceImagePath,
        string documentJson,
        Guid teacherId,
        Guid? baseEditToken)
    {
        var repository = _annotationRepository
            ?? throw new InvalidOperationException("Annotation repository is not configured");
        var homework = await _homeworkRepository.GetByIdAsync(homeworkId)
            ?? throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "作业不存在");
        if (teacherId == Guid.Empty)
            throw new HomeworkValidationException("HOMEWORK_FORBIDDEN", "无法识别批改教师");
        if (homework.HomeworkType != HomeworkTypeConstants.Normal)
            throw new HomeworkValidationException("HOMEWORK_NOT_NORMAL", "作业类型不是一次性作业");
        if (homework.Status is not ((int)HomeworkStatus.Submitted) and not ((int)HomeworkStatus.Reviewed))
            throw new HomeworkValidationException("HOMEWORK_INVALID_STATUS", "只有已提交作业可以添加批注");

        var detail = await _homeworkDetailRepository.GetByHomeworkIdAsync(homeworkId)
            ?? throw new HomeworkValidationException("HOMEWORK_DETAIL_NOT_FOUND", "作业详情不存在");
        var normalizedSource = sourceImagePath.Trim();
        if (!detail.ImagePaths.Contains(normalizedSource, StringComparer.Ordinal))
            throw new HomeworkValidationException("HOMEWORK_INVALID_IMAGE_PATH", "批注原图不属于该作业");
        ValidateAnnotationDocument(documentJson);

        var annotation = await repository.GetByHomeworkAndSourceAsync(homeworkId, normalizedSource);
        var now = DateTimeOffset.UtcNow;
        if (annotation == null)
        {
            if (baseEditToken.HasValue)
                throw new HomeworkValidationException("HOMEWORK_ANNOTATION_CONFLICT", "批注数据已经变化，请刷新后重试");
            annotation = new HomeworkAnnotationModel
            {
                Id = Guid.NewGuid(),
                HomeworkId = homeworkId,
                SourceImagePath = normalizedSource,
                DocumentJson = documentJson,
                EditToken = Guid.NewGuid(),
                UpdatedBy = teacherId,
                CreatedAt = now,
                UpdatedAt = now
            };
            await repository.AddAsync(annotation);
            await _unitOfWork.SaveChangesAsync();
            return annotation;
        }

        if (!baseEditToken.HasValue || annotation.EditToken != baseEditToken.Value)
        {
            throw new HomeworkValidationException("HOMEWORK_ANNOTATION_CONFLICT", "批注数据已经变化，请刷新后重试");
        }

        var expectedEditToken = annotation.EditToken;
        annotation.DocumentJson = documentJson;
        annotation.EditToken = Guid.NewGuid();
        annotation.UpdatedBy = teacherId;
        annotation.UpdatedAt = now;
        if (!await repository.TryUpdateAsync(annotation, expectedEditToken))
            throw new HomeworkValidationException("HOMEWORK_ANNOTATION_CONFLICT", "批注数据已经变化，请刷新后重试");
        return annotation;
    }

    private static void ValidateAnnotationDocument(string documentJson)
    {
        if (string.IsNullOrWhiteSpace(documentJson) || documentJson.Length > 1_000_000)
            throw new HomeworkValidationException("HOMEWORK_INVALID_ANNOTATION", "批注数据为空或过大");
        try
        {
            using var document = JsonDocument.Parse(documentJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("marks", out var marks)
                || marks.ValueKind != JsonValueKind.Array
                || marks.GetArrayLength() > 2000)
                throw new HomeworkValidationException("HOMEWORK_INVALID_ANNOTATION", "批注数据格式无效");
        }
        catch (JsonException)
        {
            throw new HomeworkValidationException("HOMEWORK_INVALID_ANNOTATION", "批注数据格式无效");
        }
    }

    public async Task<(HomeworkModel homework, HomeworkDetailModel detail)> CreateHomeworkAsync(
        HomeworkModel homework, List<string>? imagePaths, string? assignmentInstructions,
        List<HomeworkAttachmentModel>? attachments = null)
    {
        if (homework.HomeworkType == HomeworkTypeConstants.VocabularyPlan)
            throw new HomeworkValidationException("HOMEWORK_VOCABULARY_RETIRED", "Vocabulary is a daily routine, not homework.");
        ValidateHomeworkData(homework, imagePaths, assignmentInstructions, "作业");
        var normalizedInstructions = NormalizeAssignmentInstructions(assignmentInstructions);
        homework.AssignmentInstructions = normalizedInstructions;
        NormalizeGradingConfiguration(homework);

        if (homework.Id == Guid.Empty) homework.Id = Guid.NewGuid();
        var normalizedAttachments = ValidateAssignmentAttachments(homework, attachments);
        homework.CreatedAt = DateTimeOffset.UtcNow;
        homework.Status = (int)HomeworkStatus.Pending;

        await _homeworkRepository.AddAsync(homework);

        var detail = new HomeworkDetailModel
        {
            Id = Guid.NewGuid(),
            HomeworkId = homework.Id,
            AssignmentInstructions = normalizedInstructions,
            ImagePaths = imagePaths ?? new List<string>()
        };
        await _homeworkDetailRepository.AddAsync(detail);
        if (normalizedAttachments.Count > 0)
            await AttachmentRepository.ReplaceAsync(homework, normalizedAttachments);

        var processLog = new HomeworkProcessLogModel
        {
            Id = Guid.NewGuid(),
            HomeworkId = homework.Id,
            Action = (int)ProcessAction.Created,
            Details = "Homework created",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await _processLogRepository.AddAsync(processLog);

        await _unitOfWork.SaveChangesAsync();

        return (homework, detail);
    }

    public async Task<(HomeworkModel? homework, HomeworkDetailModel? detail)> GetHomeworkAsync(Guid id)
    {
        var homework = await _homeworkRepository.GetByIdAsync(id);
        if (homework == null) return (null, null);

        var detail = await _homeworkDetailRepository.GetByHomeworkIdAsync(id);
        return (homework, detail);
    }

    public async Task<bool> SubmitHomeworkAsync(Guid homeworkId, string studentId,
        List<string>? imagePaths, string? comments)
    {
        var homework = await _homeworkRepository.GetByIdAsync(homeworkId);
        if (homework == null) return false;
        if (homework.StudentId != studentId) return false;
        if (homework.HomeworkType != HomeworkTypeConstants.Normal)
            throw new HomeworkValidationException("HOMEWORK_NOT_NORMAL", "作业类型不是一次性作业");
        if (homework.Status != (int)HomeworkStatus.Pending
            && homework.Status != (int)HomeworkStatus.Submitted
            && homework.Status != (int)HomeworkStatus.Reviewed)
            throw new HomeworkValidationException("HOMEWORK_INVALID_STATUS", "当前作业状态不允许提交");

        var normalizedPaths = imagePaths?
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? new List<string>();
        if (normalizedPaths.Count == 0 && string.IsNullOrWhiteSpace(comments))
            throw new HomeworkValidationException(
                "HOMEWORK_IMAGE_OR_COMMENT_REQUIRED",
                "作业图片和备注不能同时为空");
        if (normalizedPaths.Count > MaxSubmissionImageCount)
            throw new HomeworkValidationException(
                "HOMEWORK_INVALID_IMAGE_COUNT",
                $"单次作业图片不能超过{MaxSubmissionImageCount}张");

        var expectedPrefix = $"uploads/homework/{homeworkId:D}/{studentId}/";
        if (normalizedPaths.Any(path => !path.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)))
            throw new HomeworkValidationException("HOMEWORK_INVALID_IMAGE_PATH", "作业图片路径无效");

        var detail = await _homeworkDetailRepository.GetByHomeworkIdAsync(homeworkId);
        if (detail == null)
            throw new HomeworkValidationException("HOMEWORK_DETAIL_NOT_FOUND", "作业详情不存在");

        var mergedPaths = detail.ImagePaths
            .Concat(normalizedPaths)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (mergedPaths.Count > MaxHomeworkImageCount)
            throw new HomeworkValidationException(
                "HOMEWORK_INVALID_IMAGE_COUNT",
                $"单个作业图片总数不能超过{MaxHomeworkImageCount}张");

        var previousStatus = homework.Status;
        var submittedAt = DateTimeOffset.UtcNow;
        if (previousStatus == (int)HomeworkStatus.Pending)
            homework.Status = (int)HomeworkStatus.Submitted;
        homework.UpdatedAt = submittedAt;

        detail.ImagePaths = mergedPaths;
        if (!string.IsNullOrWhiteSpace(comments))
            detail.SubmissionComments = comments.Trim();
        detail.SubmittedAt = submittedAt;
        await _homeworkDetailRepository.UpdateAsync(detail);

        var processLog = new HomeworkProcessLogModel
        {
            Id = Guid.NewGuid(),
            HomeworkId = homeworkId,
            Action = (int)ProcessAction.Submitted,
            Details = previousStatus == (int)HomeworkStatus.Pending
                ? "Homework submitted"
                : "Homework submission updated",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await _processLogRepository.AddAsync(processLog);

        await _homeworkRepository.UpdateAsync(homework);
        await _unitOfWork.SaveChangesAsync();
        return true;
    }

    public async Task<bool> ReviewHomeworkAsync(Guid homeworkId, string reviewerId,
        string? reviewComments, decimal? gradeValue)
    {
        var homework = await _homeworkRepository.GetByIdAsync(homeworkId);
        if (homework == null) return false;
        if (!Guid.TryParse(reviewerId, out var reviewerGuid) || reviewerGuid == Guid.Empty)
            throw new HomeworkValidationException("HOMEWORK_FORBIDDEN", "无法识别批阅教师");
        if (homework.HomeworkType != HomeworkTypeConstants.Normal)
            throw new HomeworkValidationException("HOMEWORK_NOT_NORMAL", "作业类型不是一次性作业");
        if (homework.Status is not ((int)HomeworkStatus.Submitted) and not ((int)HomeworkStatus.Reviewed))
            throw new HomeworkValidationException("HOMEWORK_INVALID_STATUS", "只有已提交或已批阅作业可以批阅");

        NormalizeGradingConfiguration(homework);
        ValidateGradeValue(homework, gradeValue);

        var detail = await _homeworkDetailRepository.GetByHomeworkIdAsync(homeworkId);
        if (detail == null)
            throw new HomeworkValidationException("HOMEWORK_DETAIL_NOT_FOUND", "作业详情不存在");

        var isUpdate = homework.Status == (int)HomeworkStatus.Reviewed;
        var previousGradeValue = detail.GradeValue ?? detail.Score;
        var previousComments = detail.ReviewComments;
        var reviewedAt = DateTimeOffset.UtcNow;
        homework.Status = (int)HomeworkStatus.Reviewed;
        homework.UpdatedAt = reviewedAt;
        detail.GradeValue = homework.GradingType == GradingTypeConstants.CommentOnly
            ? null
            : gradeValue;
        detail.Score = ShouldMirrorLegacyScore(homework, gradeValue)
            ? decimal.ToInt32(gradeValue!.Value)
            : null;
        detail.ReviewComments = string.IsNullOrWhiteSpace(reviewComments) ? null : reviewComments.Trim();
        detail.ReviewedBy = reviewerGuid;
        detail.ReviewedAt = reviewedAt;

        var processLog = new HomeworkProcessLogModel
        {
            Id = Guid.NewGuid(),
            HomeworkId = homeworkId,
            Action = (int)ProcessAction.Reviewed,
            Details = BuildReviewLogDetails(
                isUpdate,
                reviewerGuid,
                homework.GradingType!,
                previousGradeValue,
                detail.GradeValue,
                previousComments,
                detail.ReviewComments),
            CreatedAt = DateTimeOffset.UtcNow
        };
        await _processLogRepository.AddAsync(processLog);

        await _homeworkDetailRepository.UpdateAsync(detail);
        await _homeworkRepository.UpdateAsync(homework);
        await _unitOfWork.SaveChangesAsync();
        return true;
    }

    public async Task<(List<HomeworkModel> Items, int TotalCount, Dictionary<int, int> StatusCounts)> GetHomeworkListAsync(
        string studentId, int subject, int status, int page, int size,
        DateTimeOffset? createdFrom = null, DateTimeOffset? createdBefore = null)
    {
        if (page <= 0) page = 1;
        if (size <= 0) size = 10;
        if (size > 100) size = 100;

        var range = HomeworkDateRange.Create(createdFrom, createdBefore);
        if ((long)(page - 1) * size > int.MaxValue)
            throw new HomeworkValidationException("HOMEWORK_INVALID_PAGINATION", "Pagination offset is too large.");
        return await _homeworkRepository.GetListAsync(studentId, subject, status, page, size, range);
    }

    public async Task<bool> LogHomeworkProcessAsync(Guid homeworkId, string studentId,
        ProcessAction action, string details)
    {
        var homework = await _homeworkRepository.GetByIdAsync(homeworkId);
        if (homework == null) return false;

        var processLog = new HomeworkProcessLogModel
        {
            Id = Guid.NewGuid(),
            HomeworkId = homeworkId,
            Action = (int)action,
            Details = details,
            CreatedAt = DateTimeOffset.UtcNow
        };
        await _processLogRepository.AddAsync(processLog);
        await _unitOfWork.SaveChangesAsync();
        return true;
    }

    public async Task<List<HomeworkProcessLogModel>> GetHomeworkProcessHistoryAsync(Guid homeworkId)
    {
        return await _processLogRepository.GetByHomeworkIdAsync(homeworkId);
    }

    #region PeriodicCheckIn

    public async Task<List<Guid>> CreatePeriodicTaskAsync(
        List<string> studentIds, Guid teacherId, int subject,
        string? title, int periodDays, DateOnly startDate, string? assignmentInstructions = null,
        Guid? homeworkId = null, List<HomeworkAttachmentModel>? attachments = null)
    {
        var distinctStudentIds = NormalizeDistinctStudentIds(studentIds);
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

        var normalizedInstructions = NormalizeAssignmentInstructions(assignmentInstructions);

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

        var normalizedAttachments = ValidateAssignmentAttachments(homework, attachments);
        await _homeworkRepository.AddAsync(homework);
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
        var homework = await _homeworkRepository.GetByIdAsync(homeworkId);
        if (homework == null)
            throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "Homework not found");

        if (homework.HomeworkType != HomeworkTypeConstants.PeriodicCheckIn)
            throw new HomeworkValidationException("HOMEWORK_NOT_PERIODIC", "Homework is not PeriodicCheckIn type");

        EnsureStudentOwnsHomework(homework, studentId);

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
        var homework = await _homeworkRepository.GetByIdAsync(homeworkId);
        if (homework == null)
            throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "Homework not found");

        if (homework.HomeworkType != HomeworkTypeConstants.PeriodicCheckIn)
            throw new HomeworkValidationException("HOMEWORK_NOT_PERIODIC", "Homework is not PeriodicCheckIn type");

        // Teacher Portal already verified that the caller manages the requested student.
        // The task creator therefore does not participate in this read authorization.
        var siblings = await _homeworkRepository.GetSiblingsByBatchAsync(homework);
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
        var submissions = await _dailySubmissionRepository.GetByHomeworkAndStudentAsync(homework.Id, studentId);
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
        var homework = await _homeworkRepository.GetByIdAsync(homeworkId);
        if (homework == null)
            throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "Homework not found");

        if (homework.HomeworkType != HomeworkTypeConstants.PeriodicCheckIn)
            throw new HomeworkValidationException("HOMEWORK_NOT_PERIODIC", "Homework is not PeriodicCheckIn type");

        EnsureStudentOwnsHomework(homework, studentId);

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

        var existing = await _dailySubmissionRepository.GetAsync(homeworkId, studentId, subDate);

        if (existing != null)
        {
            // Idempotent upsert: overwrite image_paths and update timestamp
            existing.ImagePaths = imagePaths;
            existing.SubmittedAt = DateTimeOffset.UtcNow;
            existing.Status = SubmissionStatusConstants.Submitted;
            await _dailySubmissionRepository.UpdateAsync(existing);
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

        await _dailySubmissionRepository.AddAsync(submission);

        // Update homework status to Submitted on first daily submit
        if (homework.Status == (int)HomeworkStatus.Pending)
        {
            homework.Status = (int)HomeworkStatus.Submitted;
            homework.UpdatedAt = DateTimeOffset.UtcNow;
            await _homeworkRepository.UpdateAsync(homework);
        }

        await _unitOfWork.SaveChangesAsync();

        _logger.LogInformation(
            "DailySubmit created: Homework={HomeworkId}, Student={StudentId}, Date={SubDate}",
            homeworkId, studentId, subDate);
        return submission;
    }

    public async Task<List<StudentProgressModel>> GetStudentsProgressAsync(Guid homeworkId, Guid teacherId)
    {
        var homework = await _homeworkRepository.GetByIdAsync(homeworkId);
        if (homework == null)
            throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "Homework not found");

        if (homework.HomeworkType != HomeworkTypeConstants.PeriodicCheckIn)
            throw new HomeworkValidationException("HOMEWORK_NOT_PERIODIC", "Homework is not PeriodicCheckIn type");

        // PeriodicCheckIn stores one Homework row per student and aggregates the complete batch.
        // BatchId is preferred; legacy rows use the full task configuration signature.
        var siblings = await _homeworkRepository.GetSiblingsByBatchAsync(homework);
        var siblingHomeworkIds = siblings.Select(h => h.Id).Distinct().ToList();

        var submissions = await _dailySubmissionRepository.GetByHomeworkIdsAsync(siblingHomeworkIds);
        var submissionsByStudent = submissions.ToLookup(s => s.StudentId);

        var periodDays = homework.PeriodDays ?? 0;
        var result = new List<StudentProgressModel>();
        var seenStudentIds = new HashSet<Guid>();

        foreach (var sibling in siblings)
        {
            if (!Guid.TryParse(sibling.StudentId, out var studentGuid)
                || !seenStudentIds.Add(studentGuid))
                continue;

            var studentSubmissions = submissionsByStudent[studentGuid].ToList();
            var actualDays = studentSubmissions
                .Where(s => s.Status == SubmissionStatusConstants.Submitted)
                .Select(s => s.SubDate)
                .Distinct()
                .Count();
            var completionRate = periodDays > 0
                ? Math.Min((double)actualDays / periodDays, 1d)
                : 0;

            result.Add(new StudentProgressModel
            {
                StudentId = studentGuid.ToString(),
                ActualDays = actualDays,
                RequiredDays = periodDays,
                CompletionRate = Math.Round(completionRate, 4),
                LastSubmittedOn = studentSubmissions
                    .Where(s => s.Status == SubmissionStatusConstants.Submitted && s.SubmittedAt.HasValue)
                    .OrderByDescending(s => s.SubDate)
                    .Select(s => s.SubDate)
                    .FirstOrDefault()
            });
        }

        return result;
    }

    public async Task<List<StudentProgressModel>> GetStudentProgressAsync(
        Guid homeworkId, Guid studentId)
    {
        var homework = await _homeworkRepository.GetByIdAsync(homeworkId);
        if (homework == null)
            throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "Homework not found");

        if (homework.HomeworkType != HomeworkTypeConstants.PeriodicCheckIn)
            throw new HomeworkValidationException("HOMEWORK_NOT_PERIODIC", "Homework is not PeriodicCheckIn type");

        var siblings = await _homeworkRepository.GetSiblingsByBatchAsync(homework);
        var studentHomework = siblings.FirstOrDefault(h =>
            Guid.TryParse(h.StudentId, out var siblingStudentId) && siblingStudentId == studentId);
        if (studentHomework == null)
            throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "Homework not found");

        var submissions = await _dailySubmissionRepository.GetByHomeworkAndStudentAsync(
            studentHomework.Id, studentId);
        var submitted = submissions
            .Where(s => s.Status == SubmissionStatusConstants.Submitted)
            .ToList();
        var periodDays = studentHomework.PeriodDays ?? 0;
        var actualDays = submitted.Select(s => s.SubDate).Distinct().Count();

        return new List<StudentProgressModel>
        {
            new()
            {
                StudentId = studentId.ToString(),
                ActualDays = actualDays,
                RequiredDays = periodDays,
                CompletionRate = periodDays > 0
                    ? Math.Round(Math.Min((double)actualDays / periodDays, 1d), 4)
                    : 0,
                LastSubmittedOn = submitted
                    .Where(s => s.SubmittedAt.HasValue)
                    .OrderByDescending(s => s.SubDate)
                    .Select(s => s.SubDate)
                    .FirstOrDefault()
            }
        };
    }

    private static List<string> NormalizeDistinctStudentIds(IEnumerable<string>? studentIds)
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

    private static void EnsureStudentOwnsHomework(HomeworkModel homework, Guid requestStudentId)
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

        return await _homeworkRepository.GetPeriodicBatchesByTeacherAsync(teacherId, subject, page, size);
    }

    public async Task<(List<TeacherTaskSummaryModel> Items, int TotalCount, Dictionary<int, int> StatusCounts)> GetStudentTasksAsync(
        string studentId, int subject, int status, string? homeworkType, int page, int size)
    {
        if (string.IsNullOrWhiteSpace(studentId))
            throw new HomeworkValidationException("HOMEWORK_STUDENT_IDS_REQUIRED", "请选择学生");
        if (page <= 0) page = 1;
        if (size <= 0) size = 20;
        if (size > 100) size = 100;

        return await _homeworkRepository.GetStudentTasksAsync(
            studentId.Trim(), subject, status, homeworkType, page, size);
    }

    public Task<(List<string> Paths, bool HasMore)> GetImageReferencesAsync(int page, int size)
    {
        if (page <= 0) page = 1;
        if (size <= 0) size = 500;
        if (size > 1000) size = 1000;
        return _homeworkRepository.GetImageReferencesAsync(page, size);
    }

    #endregion

    private static void ValidateHomeworkData(HomeworkModel homework,
        List<string>? imagePaths, string? comments, string prefix)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(homework.StudentId))
            errors.Add($"{prefix}缺少学生ID");

        if (homework.Subject < 0 || homework.Subject > 9)
            errors.Add($"{prefix}学科值无效（有效范围：0-9）");

        // Normal homework creation does not require images or comments.
        // Submission validation remains in SubmitHomeworkAsync.
        var isNormal = string.IsNullOrEmpty(homework.HomeworkType)
                       || homework.HomeworkType == HomeworkTypeConstants.Normal;

        if (isNormal && (!homework.TeacherId.HasValue || homework.TeacherId == Guid.Empty))
            errors.Add($"{prefix}缺少教师ID");

        if (!isNormal)
        {
            var hasImages = imagePaths != null && imagePaths.Count > 0;
            var hasComments = !string.IsNullOrWhiteSpace(comments);

            if (!hasImages && !hasComments)
                errors.Add($"{prefix}作业图片和备注不能同时为空，至少需要提供一项");

            if (hasImages && imagePaths!.Count > 9)
                errors.Add($"{prefix}作业图片不能超过9张");
        }
        else
        {
            // For normal homework, validate only the image limit when images are provided.
            if (imagePaths != null && imagePaths.Count > 9)
                errors.Add($"{prefix}作业图片不能超过9张");
        }

        if (errors.Count > 0)
            throw new HomeworkValidationException(string.Join("; ", errors));
    }

    private static string? NormalizeAssignmentInstructions(string? assignmentInstructions)
    {
        if (string.IsNullOrWhiteSpace(assignmentInstructions))
            return null;

        var normalized = assignmentInstructions.Trim();
        if (normalized.Length > MaxAssignmentInstructionsLength)
        {
            throw new HomeworkValidationException(
                "HOMEWORK_INVALID_INSTRUCTIONS",
                $"作业详情及要求不能超过{MaxAssignmentInstructionsLength}个字符");
        }

        return normalized;
    }

    private static void NormalizeGradingConfiguration(HomeworkModel homework)
    {
        if (homework.HomeworkType != HomeworkTypeConstants.Normal)
            return;

        var gradingType = string.IsNullOrWhiteSpace(homework.GradingType)
            ? GradingTypeConstants.Points
            : homework.GradingType.Trim();
        gradingType = gradingType.ToLowerInvariant() switch
        {
            "percentage" => GradingTypeConstants.Percentage,
            "points" => GradingTypeConstants.Points,
            "commentonly" => GradingTypeConstants.CommentOnly,
            _ => throw new HomeworkValidationException(
                "HOMEWORK_INVALID_GRADING_TYPE",
                "批阅方式无效"),
        };

        homework.GradingType = gradingType;
        if (gradingType == GradingTypeConstants.Points)
        {
            var maxScore = homework.MaxScore ?? DefaultMaxScore;
            if (maxScore < 0.01m
                || maxScore > MaximumAllowedScore
                || decimal.Round(maxScore, 2) != maxScore)
            {
                throw new HomeworkValidationException(
                    "HOMEWORK_INVALID_MAX_SCORE",
                    "满分必须在0.01到10000之间，且最多保留两位小数");
            }

            homework.MaxScore = maxScore;
            return;
        }

        homework.MaxScore = null;
    }

    private static void ValidateGradeValue(HomeworkModel homework, decimal? gradeValue)
    {
        if (homework.GradingType == GradingTypeConstants.CommentOnly)
        {
            if (gradeValue.HasValue)
            {
                throw new HomeworkValidationException(
                    "HOMEWORK_GRADE_VALUE_NOT_ALLOWED",
                    "仅评语方式不能填写数值结果");
            }

            return;
        }

        if (!gradeValue.HasValue)
            throw new HomeworkValidationException("HOMEWORK_GRADE_VALUE_REQUIRED", "请填写批阅结果");
        if (decimal.Round(gradeValue.Value, 2) != gradeValue.Value)
        {
            throw new HomeworkValidationException(
                "HOMEWORK_INVALID_GRADE_VALUE",
                "批阅结果最多保留两位小数");
        }

        var maximum = homework.GradingType == GradingTypeConstants.Percentage
            ? 100m
            : homework.MaxScore ?? DefaultMaxScore;
        if (gradeValue.Value < 0m || gradeValue.Value > maximum)
        {
            throw new HomeworkValidationException(
                "HOMEWORK_INVALID_GRADE_VALUE",
                $"批阅结果必须在0到{maximum.ToString("0.##", CultureInfo.InvariantCulture)}之间");
        }
    }

    private static bool ShouldMirrorLegacyScore(HomeworkModel homework, decimal? gradeValue)
        => homework.GradingType == GradingTypeConstants.Points
           && homework.MaxScore == DefaultMaxScore
           && gradeValue.HasValue
           && decimal.Truncate(gradeValue.Value) == gradeValue.Value
           && gradeValue.Value is >= 0m and <= 100m;

    private static string BuildReviewLogDetails(
        bool isUpdate,
        Guid reviewerId,
        string gradingType,
        decimal? previousValue,
        decimal? currentValue,
        string? previousComments,
        string? currentComments)
    {
        static string FormatValue(decimal? value)
            => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "none";

        return $"Homework review {(isUpdate ? "updated" : "completed")}. "
               + $"Reviewer: {reviewerId:D}; GradingType: {gradingType}; "
               + $"Value: {FormatValue(previousValue)} -> {FormatValue(currentValue)}; "
               + $"CommentsChanged: {!string.Equals(previousComments, currentComments, StringComparison.Ordinal)}";
    }
}
