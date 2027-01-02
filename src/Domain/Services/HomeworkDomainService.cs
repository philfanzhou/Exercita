using Microsoft.Extensions.Logging;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;

namespace Exercita.Domain.Services;

public partial class HomeworkDomainService
{
    private const int MaxSubmissionImageCount = 9;
    private const int MaxHomeworkImageCount = 30;
    private const int MaxAssignmentInstructionsLength = 2000;

    private readonly IHomeworkRepository _homework;
    private readonly IHomeworkDetailRepository _details;
    private readonly IHomeworkProcessLogRepository _processLog;
    private readonly IHomeworkDailySubmissionRepository _dailySubmissions;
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
        IHomeworkImageCleaner? imageCleaner = null, IUploadDigests? uploads = null)
    {
        _homework = homeworkRepository;
        _details = homeworkDetailRepository;
        _processLog = processLogRepository;
        _dailySubmissions = dailySubmissionRepository;
        _unitOfWork = unitOfWork;
        _logger = logger;
        _annotationRepository = annotationRepository;
        _attachmentRepository = attachmentRepository;
        _imageCleaner = imageCleaner;
        _uploads = uploads;
    }

    public async Task<(HomeworkModel homework, HomeworkDetailModel detail)> CreateHomeworkAsync(
        HomeworkModel homework, List<string>? imagePaths, string? assignmentInstructions,
        List<HomeworkAttachmentModel>? attachments = null, CancellationToken cancellationToken = default)
    {
        if (homework.HomeworkType == HomeworkTypeConstants.VocabularyPlan)
            throw new HomeworkValidationException("HOMEWORK_VOCABULARY_RETIRED", "Vocabulary is a daily routine, not homework.");
        ValidateAssignment(homework, imagePaths, assignmentInstructions);
        var normalizedInstructions = NormalizeInstructions(assignmentInstructions);
        homework.AssignmentInstructions = normalizedInstructions;
        NormalizeGrading(homework);

        if (homework.Id == Guid.Empty) homework.Id = Guid.NewGuid();
        var normalizedAttachments = ValidateAttachments(homework, attachments);
        await CheckAttachmentsAsync(normalizedAttachments, cancellationToken);
        homework.CreatedAt = DateTimeOffset.UtcNow;
        homework.Status = (int)HomeworkStatus.Pending;

        await _homework.AddAsync(homework, cancellationToken);

        var detail = new HomeworkDetailModel
        {
            Id = Guid.NewGuid(),
            HomeworkId = homework.Id,
            AssignmentInstructions = normalizedInstructions,
            ImagePaths = imagePaths ?? new List<string>()
        };
        await _details.AddAsync(detail, cancellationToken);
        if (normalizedAttachments.Count > 0)
            await AttachmentRepository.ReplaceAsync(homework, normalizedAttachments, cancellationToken);

        var processLog = new HomeworkProcessLogModel
        {
            Id = Guid.NewGuid(),
            HomeworkId = homework.Id,
            Action = (int)ProcessAction.Created,
            Details = "Homework created",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await _processLog.AddAsync(processLog, cancellationToken);

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        return (homework, detail);
    }

    public async Task<(HomeworkModel? homework, HomeworkDetailModel? detail)> GetHomeworkAsync(Guid id,
        CancellationToken cancellationToken = default)
    {
        var homework = await _homework.GetByIdAsync(id, cancellationToken);
        if (homework == null) return (null, null);

        var detail = await _details.GetByHomeworkIdNoTrackingAsync(id, cancellationToken);
        if (detail != null)
        {
            var states = await ReservationsAsync(detail.ImagePaths, cancellationToken);
            detail.FailedPositions = Failures(detail.ImagePaths, states);
            detail.ImagesPending = states.ContainsValue(false);
        }
        return (homework, detail);
    }

    public async Task<bool> SubmitHomeworkAsync(Guid homeworkId, string studentId,
        List<string>? imagePaths, string? comments, CancellationToken cancellationToken = default, int[]? replaceFailed = null)
    {
        // The submit endpoint holds the homework row lock through the outer transaction.
        var homework = await _homework.GetByIdAsync(homeworkId, cancellationToken);
        if (homework == null) return false;
        if (homework.StudentId != studentId) return false;
        if (homework.HomeworkType != HomeworkTypeConstants.Normal)
            throw NotNormalTypeError();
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

        var detail = await _details.GetByHomeworkIdAsync(homeworkId, cancellationToken);
        if (detail == null)
            throw DetailNotFoundError();

        if (normalizedPaths.Count > 0)
            await CheckPhotosAsync(normalizedPaths, detail.ImagePaths, null, cancellationToken);
        var unchangedComments = string.IsNullOrWhiteSpace(comments) || comments.Trim() == detail.SubmissionComments;
        if (homework.Status != (int)HomeworkStatus.Pending && detail.SubmittedAt.HasValue &&
            normalizedPaths.Count > 0 && unchangedComments &&
            normalizedPaths.All(path => detail.ImagePaths.Contains(path, StringComparer.OrdinalIgnoreCase)))
            return true;

        var failed = Failures(detail.ImagePaths, await ReservationsAsync(detail.ImagePaths, cancellationToken));
        var repairing = replaceFailed is { Length: > 0 };
        var mergedPaths = detail.ImagePaths.ToList();
        string[] retired = [];
        if (repairing)
        {
            if (!failed.Take(9).SequenceEqual(replaceFailed!) || replaceFailed!.Length != normalizedPaths.Count ||
                normalizedPaths.Any(p => detail.ImagePaths.Contains(p, StringComparer.OrdinalIgnoreCase)))
                throw new HomeworkValidationException("HOMEWORK_PHOTOS_CHANGED", "待换图片已变化，请刷新作业");
            retired = replaceFailed.Select(i => detail.ImagePaths[i - 1]).ToArray();
            for (int i = 0; i < replaceFailed.Length; i++) mergedPaths[failed[i] - 1] = normalizedPaths[i];
        }
        else
        {
            if (failed.Length > 0 && normalizedPaths.Count > 0)
                throw new HomeworkValidationException("HOMEWORK_INVALID_PHOTO", "请先更换无法处理的图片");
            mergedPaths = mergedPaths.Concat(normalizedPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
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
        if (!repairing && failed.Length == 0) detail.SubmittedAt = submittedAt;
        await _details.UpdateAsync(detail, cancellationToken);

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
        await _processLog.AddAsync(processLog, cancellationToken);

        await _homework.UpdateAsync(homework, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        // The homework trigger can run before the detail trigger. Keep the old
        // reservation until both writes have finished in the endpoint transaction.
        if (retired.Length > 0) await _uploads!.ReleaseFailedAsync(retired, cancellationToken);
        return true;
    }

    public async Task<(List<HomeworkModel> Items, int TotalCount, Dictionary<int, int> StatusCounts)> GetHomeworkListAsync(
        string studentId, int subject, int status, int page, int size,
        DateTimeOffset? createdFrom = null, DateTimeOffset? createdBefore = null,
        CancellationToken cancellationToken = default)
    {
        page = Paging.NormalizePage(page);
        size = Paging.NormalizeSize(size, Paging.DefaultListSize);

        var range = HomeworkDateRange.Create(createdFrom, createdBefore);
        ValidatePageOffset(page, size);
        return await _homework.GetListAsync(studentId, subject, status, page, size, range, cancellationToken);
    }

    public async Task<(List<TeacherTaskSummaryModel> Items, int TotalCount, Dictionary<int, int> StatusCounts)> GetStudentTasksAsync(
        string? studentId, int subject, int status, string? homeworkType, int page, int size,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(studentId))
            throw new HomeworkValidationException("HOMEWORK_STUDENT_IDS_REQUIRED", "请选择学生");
        page = Paging.NormalizePage(page);
        size = Paging.NormalizeSize(size, Paging.DefaultTeacherTaskSize);

        ValidatePageOffset(page, size);
        return await _homework.GetStudentTasksAsync(
            studentId.Trim(), subject, status, homeworkType, page, size, cancellationToken);
    }

    private static void ValidatePageOffset(int page, int size)
    {
        if ((long)(page - 1) * size > int.MaxValue)
            throw new HomeworkValidationException("HOMEWORK_INVALID_PAGINATION", "Pagination offset is too large.");
    }

    // Shared domain validation failures. Keeping the error code and message in one place
    // stops the same rule from drifting between the partial service files.
    private static HomeworkValidationException NotNormalTypeError()
        => new("HOMEWORK_NOT_NORMAL", "作业类型不是一次性作业");

    private static HomeworkValidationException DetailNotFoundError()
        => new("HOMEWORK_DETAIL_NOT_FOUND", "作业详情不存在");

    private static HomeworkValidationException AnnotationConflictError()
        => new("HOMEWORK_ANNOTATION_CONFLICT", "批注数据已经变化，请刷新后重试");

    private static HomeworkValidationException InvalidAnnotationFormatError()
        => new("HOMEWORK_INVALID_ANNOTATION", "批注数据格式无效");

    private static void ValidateAssignment(HomeworkModel homework,
        List<string>? imagePaths, string? instructions)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(homework.StudentId))
            errors.Add("作业缺少学生ID");

        if (!SubjectRange.IsValid(homework.Subject))
            errors.Add($"作业学科值无效（有效范围：{SubjectRange.MinSubject}-{SubjectRange.MaxSubject}）");

        // Normal homework creation does not require images or comments.
        // Submission validation remains in SubmitHomeworkAsync.
        var isNormal = string.IsNullOrEmpty(homework.HomeworkType)
                       || homework.HomeworkType == HomeworkTypeConstants.Normal;

        if (isNormal && (!homework.TeacherId.HasValue || homework.TeacherId == Guid.Empty))
            errors.Add("作业缺少教师ID");

        if (!isNormal && (imagePaths is null || imagePaths.Count == 0) && string.IsNullOrWhiteSpace(instructions))
            errors.Add("作业图片和备注不能同时为空，至少需要提供一项");

        if (imagePaths?.Count > MaxSubmissionImageCount)
            errors.Add($"作业图片不能超过{MaxSubmissionImageCount}张");

        if (errors.Count > 0)
            throw new HomeworkValidationException(string.Join("; ", errors));
    }

    private static string? NormalizeInstructions(string? assignmentInstructions)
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
}
