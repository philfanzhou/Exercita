using System.Text.RegularExpressions;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;

namespace Exercita.Domain.Services;

public partial class HomeworkDomainService
{
    /// <summary>Largest number of attachments one assignment may carry in total.</summary>
    private const int MaxAttachmentCount = 19;

    /// <summary>Largest number of attachments of kind "image" one assignment may carry.</summary>
    private const int MaxImageAttachmentCount = 9;

    /// <summary>Largest number of attachments of kind "link" one assignment may carry.</summary>
    private const int MaxLinkAttachmentCount = 10;

    /// <summary>Largest number of characters accepted in an assignment title.</summary>
    private const int MaxTitleLength = 200;

    /// <summary>Largest number of characters accepted in an attachment display name.</summary>
    private const int MaxAttachmentDisplayNameLength = 200;

    /// <summary>Largest number of characters accepted in a link URL.</summary>
    private const int MaxLinkUrlLength = 2048;

    private readonly IHomeworkAttachmentRepository? _attachmentRepository;
    private readonly IHomeworkImageCleaner? _imageCleaner;
    private IHomeworkAttachmentRepository AttachmentRepository => _attachmentRepository
        ?? throw new InvalidOperationException("Homework attachment repository is required");

    public Task<List<HomeworkAttachmentModel>> GetAssignmentAttachmentsAsync(Guid id,
        CancellationToken cancellationToken = default) =>
        _attachmentRepository?.GetAsync(id, cancellationToken) ?? Task.FromResult(new List<HomeworkAttachmentModel>());

    public async Task RegisterAssignmentUploadsAsync(Guid id, string studentId, Guid actorId, List<string> paths,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty || actorId == Guid.Empty || !Guid.TryParse(studentId, out var student) || student == Guid.Empty)
            throw new HomeworkValidationException("HOMEWORK_INVALID_REQUEST", "Upload registration requires canonical IDs");
        var homework = await _homework.GetByIdAsync(id, cancellationToken);
        if (homework != null)
        {
            EnsureAssignmentOwner(homework, actorId);
            if (!string.Equals(homework.StudentId, studentId, StringComparison.OrdinalIgnoreCase))
                throw new HomeworkValidationException("HOMEWORK_INVALID_STUDENT_ID", "Student does not own this assignment");
        }
        var target = homework ?? new HomeworkModel { Id = id, StudentId = student.ToString(), TeacherId = actorId };
        var attachments = ValidateAttachments(target, paths.Select(path =>
            new HomeworkAttachmentModel { Kind = "image", ImagePath = path }).ToList());
        await AttachmentRepository.RegisterUploadsAsync(id, target.StudentId,
            attachments.Select(a => a.ImagePath!).ToList(), cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> HasSubmissionsAsync(HomeworkModel homework, CancellationToken cancellationToken = default)
    {
        if (homework.Status != (int)HomeworkStatus.Pending) return true;
        var detail = await _details.GetByHomeworkIdAsync(homework.Id, cancellationToken);
        return await HasSubmissionsAsync(homework, detail, cancellationToken);
    }

    public async Task<bool> HasSubmissionsAsync(HomeworkModel homework, HomeworkDetailModel? detail,
        CancellationToken cancellationToken = default)
    {
        if (homework.Status != (int)HomeworkStatus.Pending) return true;
        if (detail != null && (detail.SubmittedAt.HasValue || detail.ReviewedAt.HasValue
            || detail.ReviewedBy.HasValue || detail.Score.HasValue || detail.GradeValue.HasValue
            || !string.IsNullOrWhiteSpace(detail.ReviewComments)
            || detail.ImagePaths.Count > 0 || !string.IsNullOrWhiteSpace(detail.SubmissionComments))) return true;
        if (await _dailySubmissions.ExistsForHomeworkAsync(homework.Id, cancellationToken)) return true;
        return await _processLog.ExistsWithActionsAsync(homework.Id,
            [(int)ProcessAction.Submitted, (int)ProcessAction.Reviewed], cancellationToken);
    }

    private static void EnsureAssignmentOwner(HomeworkModel homework, Guid actorId)
    {
        if (actorId == Guid.Empty || homework.TeacherId != actorId)
            throw new HomeworkValidationException("HOMEWORK_NOT_CREATOR", "Only the assignment creator can change or delete it");
        if (homework.HomeworkType is not (HomeworkTypeConstants.Normal or HomeworkTypeConstants.PeriodicCheckIn))
            throw new HomeworkValidationException("HOMEWORK_INVALID_TYPE", "This homework type cannot be changed");
    }

    public async Task<bool> UpdateAssignmentAsync(Guid id, HomeworkAssignmentUpdate update,
        CancellationToken cancellationToken = default)
    {
        var homework = await _homework.GetByIdAsync(id, cancellationToken);
        if (homework == null) return false;
        EnsureAssignmentOwner(homework, update.ActorId);
        if (update.ExpectedVersion.HasValue && update.ExpectedVersion != homework.AssignmentVersion)
            throw new HomeworkValidationException("HOMEWORK_CONFLICT", "Homework changed; reload before editing");
        if (update.Title != null && (string.IsNullOrWhiteSpace(update.Title) || update.Title.Trim().Length > MaxTitleLength))
            throw new HomeworkValidationException("HOMEWORK_INVALID_TITLE", $"Title must contain 1 to {MaxTitleLength} characters");
        var instructions = update.AssignmentInstructions == null ? null : NormalizeInstructions(update.AssignmentInstructions);
        var attachments = update.Attachments == null ? null : ValidateAttachments(homework, update.Attachments);
        if (attachments != null) await CheckAttachmentsAsync(attachments, cancellationToken);
        var changesWindow = (update.PeriodDays.HasValue && update.PeriodDays != homework.PeriodDays)
            || (update.StartDate.HasValue && update.StartDate != homework.StartDate);
        if (changesWindow)
        {
            if (homework.HomeworkType != HomeworkTypeConstants.PeriodicCheckIn)
                throw new HomeworkValidationException("HOMEWORK_NOT_PERIODIC", "Only check-in tasks have a date window");
            var periodDays = update.PeriodDays ?? homework.PeriodDays ?? 0;
            if (periodDays <= 0 || update.StartDate == default(DateOnly))
                throw new HomeworkValidationException("HOMEWORK_INVALID_DATE", "Check-in window is invalid");
            if (await HasSubmissionsAsync(homework, cancellationToken))
                throw new HomeworkValidationException("HOMEWORK_WINDOW_LOCKED", "A submitted check-in window cannot be changed");
            var start = update.StartDate ?? homework.StartDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
            CheckInWindowEnd(start, periodDays);
        }
        var resetReview = false;
        if (update.GradingType != null || update.MaxScore.HasValue)
        {
            if (homework.HomeworkType != HomeworkTypeConstants.Normal ||
                (update.GradingType != null && string.IsNullOrWhiteSpace(update.GradingType)))
                throw new HomeworkValidationException("HOMEWORK_INVALID_GRADING_TYPE", "Invalid grading scheme");

            var scheme = new HomeworkModel
            {
                GradingType = update.GradingType ?? homework.GradingType,
                MaxScore = update.MaxScore ?? homework.MaxScore
            };
            NormalizeGrading(scheme);
            var previousType = homework.GradingType ?? GradingTypeConstants.Points;
            var changed = scheme.GradingType != previousType ||
                (previousType == GradingTypeConstants.Points && scheme.MaxScore != (homework.MaxScore ?? DefaultMaxScore));
            resetReview = changed && homework.Status == (int)HomeworkStatus.Reviewed;
            if (resetReview)
            {
                if (!update.ConfirmResetForUpdatedAt.HasValue)
                    throw new HomeworkValidationException("HOMEWORK_REVIEW_RESET_REQUIRED", "Confirm the grading change before clearing the review result.");
                if (!update.ExpectedVersion.HasValue || update.ConfirmResetForUpdatedAt != (homework.UpdatedAt ?? homework.CreatedAt))
                    throw new HomeworkValidationException("HOMEWORK_CONFLICT", "The review changed. Reload before editing.");
                homework.Status = (int)HomeworkStatus.Submitted;
            }
            homework.GradingType = scheme.GradingType;
            homework.MaxScore = scheme.MaxScore;
        }
        if (update.Title != null) homework.Title = update.Title.Trim();
        if (update.AssignmentInstructions != null) homework.AssignmentInstructions = instructions;
        if (homework.HomeworkType == HomeworkTypeConstants.Normal)
        {
            if (update.ClearDeadline) homework.Deadline = null;
            else if (update.Deadline.HasValue) homework.Deadline = update.Deadline.Value.ToUniversalTime();
        }
        if (update.PeriodDays.HasValue) homework.PeriodDays = update.PeriodDays;
        if (update.StartDate.HasValue) homework.StartDate = update.StartDate;
        // Editing an old batch affects only this student's row, including legacy signature groups.
        if (homework.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn) homework.BatchId = Guid.NewGuid();
        homework.UpdatedAt = DateTimeOffset.UtcNow;
        homework.AssignedAt = homework.UpdatedAt;
        homework.AssignmentVersion++;
        if (update.AssignmentInstructions != null || resetReview)
        {
            var detail = await _details.GetByHomeworkIdAsync(id, cancellationToken);
            if (detail == null && resetReview) throw DetailNotFoundError();
            if (detail != null)
            {
                if (update.AssignmentInstructions != null) detail.AssignmentInstructions = instructions;
                if (resetReview)
                {
                    detail.Score = null;
                    detail.GradeValue = null;
                    detail.ReviewedAt = null;
                    detail.ReviewedBy = null;
                }
                await _details.UpdateAsync(detail, cancellationToken);
            }
        }
        if (attachments != null) await AttachmentRepository.ReplaceAsync(homework, attachments, cancellationToken);
        await _homework.UpdateAsync(homework, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        if (_imageCleaner != null) await _imageCleaner.CleanAsync(id, cancellationToken);
        return true;
    }

    // Null means not found; true means physical image cleanup is queued for retry.
    public async Task<bool?> DeleteAssignmentAsync(Guid id, Guid actorId, CancellationToken cancellationToken = default)
    {
        var homework = await _homework.GetByIdAsync(id, cancellationToken);
        if (homework == null) return null;
        EnsureAssignmentOwner(homework, actorId);
        if (await HasSubmissionsAsync(homework, cancellationToken))
            throw new HomeworkValidationException("HOMEWORK_ALREADY_SUBMITTED", "Submitted homework cannot be deleted");
        await AttachmentRepository.ReplaceAsync(homework, new(), cancellationToken);
        homework.DeletedAt = DateTimeOffset.UtcNow;
        homework.UpdatedAt = homework.DeletedAt;
        homework.AssignmentVersion++;
        await _homework.UpdateAsync(homework, cancellationToken);
        // Deletion and the durable image cleanup queue commit together. No submission or log is deleted.
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return _imageCleaner == null || !await _imageCleaner.CleanAsync(id, cancellationToken);
    }

    private static List<HomeworkAttachmentModel> ValidateAttachments(
        HomeworkModel homework, List<HomeworkAttachmentModel>? attachments)
    {
        if (attachments == null) return new();
        if (attachments.Any(a => a == null))
            throw new HomeworkValidationException("HOMEWORK_INVALID_ATTACHMENT", "Attachment is required");
        if (attachments.Count > MaxAttachmentCount || attachments.Count(a => a.Kind == "image") > MaxImageAttachmentCount
            || attachments.Count(a => a.Kind == "link") > MaxLinkAttachmentCount)
            throw new HomeworkValidationException("HOMEWORK_INVALID_ATTACHMENT_COUNT", $"At most {MaxImageAttachmentCount} images and {MaxLinkAttachmentCount} links are allowed");
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<HomeworkAttachmentModel>();
        foreach (var input in attachments)
        {
            var attachment = new HomeworkAttachmentModel { HomeworkId = homework.Id, Kind = input.Kind,
                DisplayName = input.DisplayName?.Trim(), SortOrder = result.Count };
            if (attachment.DisplayName?.Length > MaxAttachmentDisplayNameLength)
                throw new HomeworkValidationException("HOMEWORK_INVALID_ATTACHMENT", "Attachment name is too long");
            if (input.Kind == "image")
            {
                var prefix = $"uploads/homework_assignments/{homework.Id:D}/{homework.StudentId.ToLowerInvariant()}/";
                if (input.ImagePath == null || !Regex.IsMatch(input.ImagePath,
                    "^" + Regex.Escape(prefix) + "[a-f0-9]{32}\\.jpg\\z", RegexOptions.CultureInvariant)
                    || input.Url != null || !paths.Add(input.ImagePath))
                    throw new HomeworkValidationException("HOMEWORK_INVALID_IMAGE_PATH", "Assignment image path is invalid");
                attachment.ImagePath = input.ImagePath;
            }
            else if (input.Kind == "link")
            {
                var url = input.Url?.Trim();
                if (url == null || url.Length > MaxLinkUrlLength || input.ImagePath != null
                    || url.Any(char.IsControl) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    || uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length > 0)
                    throw new HomeworkValidationException("HOMEWORK_INVALID_LINK", "Links must be absolute HTTP or HTTPS URLs without credentials");
                attachment.Url = uri.AbsoluteUri;
            }
            else throw new HomeworkValidationException("HOMEWORK_INVALID_ATTACHMENT", "Unknown attachment kind");
            result.Add(attachment);
        }
        return result;
    }
}
