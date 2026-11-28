using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Exercita.Domain.Models;
using Exercita.Domain.Services;

namespace Exercita.Service;

/// <summary>
/// HTTP endpoints for normal Homework operations, migrated from the retired gRPC surface.
/// Business logic is delegated to HomeworkDomainService and responses use HomeworkHttpResponse.
/// </summary>
public static partial class NormalHttpEndpoints
{
    public static void MapNormalHttpEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/homework");

        group.MapPost("/", CreateAsync);
        group.MapGet("/{id:guid}", GetAsync);
        group.MapGet("/", ListAsync);
        group.MapPut("/{id:guid}", UpdateAsync);
        group.MapDelete("/{id:guid}", DeleteAsync);
        group.MapPost("/assignment-uploads", RegisterAssignmentUploadsAsync);
        group.MapPost("/{id:guid}/submit", SubmitAsync);
        group.MapPost("/{id:guid}/review", ReviewAsync);
        group.MapPost("/{id:guid}/process-log", LogProcessAsync);
        group.MapGet("/{id:guid}/process-history", GetHistoryAsync);
        group.MapPost("/{id:guid}/annotations", SaveAnnotationAsync);
        app.MapGet("/api/admin/homework/teacher/tasks", GetTeacherTasksAsync);
        app.MapGet("/api/admin/storage/image-references", GetImageReferencesAsync);
    }

    // Internal reservation: unclaimed promoted images remain eligible for durable cleanup.
    private static async Task<IResult> RegisterAssignmentUploadsAsync(
        [FromBody] AssignmentUploadRequest request, HomeworkDomainService service)
    {
        try
        {
            await service.RegisterAssignmentUploadsAsync(request.HomeworkId, request.StudentId,
                request.ActorId, request.ImagePaths ?? new());
            return HomeworkHttpResponse.Ok();
        }
        catch (HomeworkValidationException ex) { return AssignmentError(ex); }
    }

    // POST /api/homework: create homework.
    private static async Task<IResult> CreateAsync(
        [FromBody] CreateHomeworkHttpRequest request,
        HomeworkDomainService service)
    {
        if (string.IsNullOrWhiteSpace(request.StudentId))
            return HomeworkHttpResponse.BadRequest("HOMEWORK_STUDENT_IDS_REQUIRED", "缺少学生ID");

        if (request.Subject < 0 || request.Subject > 9)
            return HomeworkHttpResponse.BadRequest("HOMEWORK_INVALID_SUBJECT", "学科值无效（有效范围：0-9）");

        if (!Guid.TryParse(request.TeacherId, out var teacherId) || teacherId == Guid.Empty)
            return HomeworkHttpResponse.BadRequest("HOMEWORK_TEACHER_ID_REQUIRED", "缺少教师ID");

        // Normal homework creation does not require images or comments; those belong to submission.

        var homework = new HomeworkModel
        {
            Id = request.Id ?? Guid.NewGuid(),
            StudentId = request.StudentId,
            Subject = request.Subject,
            Title = request.Title,
            HomeworkType = HomeworkTypeConstants.Normal,
            TeacherId = teacherId,
            GradingType = request.GradingType,
            MaxScore = request.MaxScore,
            Deadline = request.Deadline
        };

        try
        {
            var (created, _) = await service.CreateHomeworkAsync(
                homework,
                request.ImagePaths,
                request.AssignmentInstructions ?? request.Comments, request.Attachments);

            return HomeworkHttpResponse.Ok(new { homework_id = created.Id.ToString() });
        }
        catch (HomeworkValidationException ex)
        {
            return AssignmentError(ex);
        }
    }

    // GET /api/homework/{id}: get homework details.
    private static async Task<IResult> GetAsync(
        Guid id,
        [FromQuery] string? studentId,
        [FromQuery] Guid? teacherId,
        HomeworkDomainService service)
    {
        var (homework, detail) = await service.GetHomeworkAsync(id);
        if (homework == null)
            return HomeworkHttpResponse.NotFound("HOMEWORK_NOT_FOUND", "作业不存在");

        // When provided, studentId must match the homework owner.
        if (!string.IsNullOrEmpty(studentId) && homework.StudentId != studentId)
            return HomeworkHttpResponse.NotFound("HOMEWORK_NOT_FOUND", "作业不存在");
        // teacherId is retained as a compatibility query parameter only. Teacher authorization
        // is student-scoped and is enforced by the trusted Portal BFF, not by task creator ID.

        var annotations = await service.GetAnnotationsAsync(id);
        var view = new HomeworkViewResponse
        {
            Id = homework.Id,
            StudentId = homework.StudentId,
            TeacherId = homework.TeacherId,
            Subject = homework.Subject,
            Title = homework.Title,
            Status = homework.Status,
            Deadline = homework.Deadline,
            CreatedAt = homework.CreatedAt,
            AssignedAt = homework.AssignedAt ?? homework.CreatedAt,
            UpdatedAt = homework.UpdatedAt,
            HomeworkType = homework.HomeworkType,
            PlanId = homework.PlanId,
            AssignmentInstructions = homework.AssignmentInstructions ?? detail?.AssignmentInstructions,
            Attachments = await service.GetAssignmentAttachmentsAsync(id),
            AssignmentVersion = homework.AssignmentVersion,
            HasSubmissions = await service.HasSubmissionsAsync(homework),
            PeriodDays = homework.PeriodDays,
            StartDate = homework.StartDate,
            GradingType = homework.HomeworkType == HomeworkTypeConstants.Normal
                ? homework.GradingType ?? GradingTypeConstants.Points
                : null,
            MaxScore = homework.HomeworkType == HomeworkTypeConstants.Normal
                && (homework.GradingType == null || homework.GradingType == GradingTypeConstants.Points)
                    ? homework.MaxScore ?? 100m
                    : null,
            Detail = detail != null ? new HomeworkDetailViewResponse
            {
                ImagePaths = detail.ImagePaths,
                Comments = detail.SubmissionComments ?? detail.Comments,
                AssignmentInstructions = detail.AssignmentInstructions,
                SubmissionComments = detail.SubmissionComments,
                SubmittedAt = detail.SubmittedAt,
                Score = detail.Score,
                GradeValue = detail.GradeValue ?? detail.Score,
                ReviewComments = detail.ReviewComments,
                ReviewedBy = detail.ReviewedBy,
                ReviewedAt = detail.ReviewedAt,
                Annotations = annotations.Select(ToAnnotationView).ToList(),
            } : null
        };

        return HomeworkHttpResponse.Ok(view);
    }

    private static async Task<IResult> SaveAnnotationAsync(
        Guid id, [FromBody] SaveHomeworkAnnotationHttpRequest request, HomeworkDomainService service)
    {
        try
        {
            var annotation = await service.SaveAnnotationAsync(
                id, request.SourceImagePath, request.DocumentJson,
                request.TeacherId, request.BaseEditToken);
            return HomeworkHttpResponse.Ok(ToAnnotationView(annotation));
        }
        catch (HomeworkValidationException ex)
        {
            return AssignmentError(ex);
        }
    }

    private static HomeworkAnnotationViewResponse ToAnnotationView(HomeworkAnnotationModel annotation) => new()
    {
        Id = annotation.Id,
        SourceImagePath = annotation.SourceImagePath,
        EditToken = annotation.EditToken,
        DocumentJson = annotation.DocumentJson,
        UpdatedAt = annotation.UpdatedAt
    };

    // GET /api/homework: list homework.
    private static async Task<IResult> ListAsync(
        [FromQuery] string? studentId,
        [FromQuery] int? subject,
        [FromQuery] int? status,
        [FromQuery] int? page,
        [FromQuery] int? size,
        [FromQuery] DateTimeOffset? createdFrom,
        [FromQuery] DateTimeOffset? createdBefore,
        HomeworkDomainService service)
    {
        // Keep pagination normalization aligned with HomeworkDomainService.
        var normalizedPage = (page is null or <= 0) ? 1 : page.Value;
        var normalizedSize = size switch
        {
            null or <= 0 => 10,
            > 100 => 100,
            _ => size.Value
        };

        try
        {
            var (items, totalCount, statusCounts) = await service.GetHomeworkListAsync(
                studentId ?? string.Empty,
                subject ?? 0,
                status ?? 0,
                normalizedPage,
                normalizedSize,
                createdFrom,
                createdBefore);

            var totalPages = normalizedSize > 0 ? (totalCount + normalizedSize - 1) / normalizedSize : 0;

            return HomeworkHttpResponse.Ok(new
            {
                items,
                statusCounts,
                pageMeta = new { page = normalizedPage, size = normalizedSize, totalCount, totalPages }
            });
        }
        catch (HomeworkValidationException ex)
        {
            return AssignmentError(ex);
        }
    }

    // PUT /api/homework/{id}: update homework.
    private static async Task<IResult> UpdateAsync(
        Guid id, [FromBody] UpdateHomeworkHttpRequest request,
        HomeworkDomainService service)
    {
        var assignmentInstructions = request.AssignmentInstructions ?? request.Comments;
        try
        {
            var success = await service.UpdateAssignmentAsync(id, new HomeworkAssignmentUpdate
            {
                ActorId = request.ActorId,
                ExpectedVersion = request.ExpectedVersion,
                Title = request.Title,
                AssignmentInstructions = assignmentInstructions,
                Deadline = request.Deadline,
                ClearDeadline = request.ClearDeadline,
                StartDate = request.StartDate,
                PeriodDays = request.PeriodDays,
                Attachments = request.Attachments,
            });

            if (!success)
                return HomeworkHttpResponse.NotFound("HOMEWORK_NOT_FOUND", "作业不存在");

            return HomeworkHttpResponse.Ok();
        }
        catch (HomeworkValidationException ex)
        {
            return AssignmentError(ex);
        }
    }

    // DELETE /api/homework/{id}: delete homework.
    private static async Task<IResult> DeleteAsync(
        Guid id, HomeworkDomainService service, [FromQuery] Guid? actorId = null)
    {
        try
        {
            var pending = await service.DeleteAssignmentAsync(id, actorId ?? Guid.Empty);
            return pending == null
                ? HomeworkHttpResponse.NotFound("HOMEWORK_NOT_FOUND", "Homework not found")
                : HomeworkHttpResponse.Ok(new { cleanupPending = pending.Value });
        }
        catch (HomeworkValidationException ex) { return AssignmentError(ex); }
    }

    private static IResult AssignmentError(HomeworkValidationException ex) => ex.ErrorCode switch
    {
        "HOMEWORK_NOT_CREATOR" => HomeworkHttpResponse.Forbidden(ex.ErrorCode, ex.Message),
        "HOMEWORK_ALREADY_SUBMITTED" or "HOMEWORK_CONFLICT" or "HOMEWORK_WINDOW_LOCKED" => HomeworkHttpResponse.Conflict(ex.ErrorCode, ex.Message),
        _ => HomeworkHttpResponse.BadRequest(ex.ErrorCode, ex.Message),
    };

    // POST /api/homework/{id}/submit: submit homework.
    private static async Task<IResult> SubmitAsync(
        Guid id, [FromBody] SubmitHomeworkHttpRequest request,
        HomeworkDomainService service)
    {
        var hasImages = request.ImagePaths is { Count: > 0 };
        var hasComments = !string.IsNullOrWhiteSpace(request.Comments);
        if (!hasImages && !hasComments)
            return HomeworkHttpResponse.BadRequest("HOMEWORK_IMAGE_OR_COMMENT_REQUIRED", "作业图片和备注不能同时为空");

        try
        {
            var success = await service.SubmitHomeworkAsync(
                id,
                request.StudentId,
                hasImages ? request.ImagePaths : null,
                request.Comments);

            if (!success)
                return HomeworkHttpResponse.NotFound("HOMEWORK_NOT_FOUND", "作业不存在或学生不匹配");

            return HomeworkHttpResponse.Ok();
        }
        catch (HomeworkValidationException ex)
        {
            return AssignmentError(ex);
        }
    }

    // POST /api/homework/{id}/review: review homework.
    private static async Task<IResult> ReviewAsync(
        Guid id, [FromBody] ReviewHomeworkHttpRequest request,
        HomeworkDomainService service)
    {
        try
        {
            var success = await service.ReviewHomeworkAsync(
                id,
                request.ReviewerId,
                request.ReviewComments,
                request.GradeValue ?? request.Score);

            if (!success)
                return HomeworkHttpResponse.NotFound("HOMEWORK_NOT_FOUND", "作业不存在");

            return HomeworkHttpResponse.Ok();
        }
        catch (HomeworkValidationException ex)
        {
            return AssignmentError(ex);
        }
    }

    // POST /api/homework/{id}/process-log: append a process log.
    private static async Task<IResult> LogProcessAsync(
        Guid id, [FromBody] LogHomeworkProcessHttpRequest request,
        HomeworkDomainService service)
    {
        var success = await service.LogHomeworkProcessAsync(
            id,
            request.StudentId,
            request.Action,
            request.Details ?? string.Empty);

        if (!success)
            return HomeworkHttpResponse.NotFound("HOMEWORK_NOT_FOUND", "作业不存在");

        return HomeworkHttpResponse.Ok();
    }

    // GET /api/homework/{id}/process-history: get process history.
    private static async Task<IResult> GetHistoryAsync(
        Guid id, HomeworkDomainService service)
    {
        var logs = await service.GetHomeworkProcessHistoryAsync(id);
        return HomeworkHttpResponse.Ok(new { items = logs });
    }

    private static async Task<IResult> GetTeacherTasksAsync(
        [FromQuery] string? studentId,
        [FromQuery] int? subject,
        [FromQuery] int? status,
        [FromQuery] string? homeworkType,
        [FromQuery] int? page,
        [FromQuery] int? size,
        HomeworkDomainService service)
    {
        var normalizedPage = page is null or <= 0 ? 1 : page.Value;
        var normalizedSize = size is null or <= 0 ? 20 : Math.Min(size.Value, 100);
        if (string.IsNullOrWhiteSpace(studentId))
            return HomeworkHttpResponse.BadRequest("HOMEWORK_STUDENT_IDS_REQUIRED", "请选择学生");

        var (items, totalCount, statusCounts) = await service.GetStudentTasksAsync(
            studentId,
            subject ?? 0,
            status ?? 0,
            homeworkType,
            normalizedPage,
            normalizedSize);
        var totalPages = (totalCount + normalizedSize - 1) / normalizedSize;
        return HomeworkHttpResponse.Ok(new
        {
            items,
            // Normal rows grouped by status before the status filter; a PeriodicCheckIn batch has
            // no status and never appears here. Consumers can read counts[status] instead of
            // re-querying with status&page=1&size=1 just for pageMeta.totalCount.
            statusCounts,
            pageMeta = new { page = normalizedPage, size = normalizedSize, totalCount, totalPages },
        });
    }

    private static async Task<IResult> GetImageReferencesAsync(
        [FromQuery] int? page,
        [FromQuery] int? size,
        HomeworkDomainService service)
    {
        var normalizedPage = page is null or <= 0 ? 1 : page.Value;
        var normalizedSize = size is null or <= 0 ? 500 : Math.Min(size.Value, 1000);
        var (paths, hasMore) = await service.GetImageReferencesAsync(normalizedPage, normalizedSize);
        return HomeworkHttpResponse.Ok(new { paths, page = normalizedPage, size = normalizedSize, hasMore });
    }
}

// ===== HTTP Request DTOs =====

public class CreateHomeworkHttpRequest
{
    public Guid? Id { get; set; }
    public List<HomeworkAttachmentModel>? Attachments { get; set; }
    public string StudentId { get; set; } = string.Empty;
    public string TeacherId { get; set; } = string.Empty;
    public int Subject { get; set; }
    public string? Title { get; set; }
    public List<string>? ImagePaths { get; set; }
    public string? AssignmentInstructions { get; set; }
    public string? GradingType { get; set; }
    public decimal? MaxScore { get; set; }
    // Legacy request alias retained for compatibility.
    public string? Comments { get; set; }
    public DateTimeOffset? Deadline { get; set; }
}

public class UpdateHomeworkHttpRequest
{
    public Guid ActorId { get; set; }
    public int? ExpectedVersion { get; set; }
    public bool ClearDeadline { get; set; }
    public int? PeriodDays { get; set; }
    public DateOnly? StartDate { get; set; }
    public List<HomeworkAttachmentModel>? Attachments { get; set; }
    public string? Title { get; set; }
    public int? Subject { get; set; }
    public string? AssignmentInstructions { get; set; }
    // Legacy request alias retained for compatibility.
    public string? Comments { get; set; }
    public DateTimeOffset? Deadline { get; set; }
}

public class SubmitHomeworkHttpRequest
{
    public string StudentId { get; set; } = string.Empty;
    public List<string>? ImagePaths { get; set; }
    public string? Comments { get; set; }
}

public class ReviewHomeworkHttpRequest
{
    public string ReviewerId { get; set; } = string.Empty;
    public string? ReviewComments { get; set; }
    public decimal? GradeValue { get; set; }
    // Legacy request alias retained for 100-point integer clients.
    public int? Score { get; set; }
}

public class SaveHomeworkAnnotationHttpRequest
{
    public string SourceImagePath { get; set; } = string.Empty;
    public string DocumentJson { get; set; } = string.Empty;
    public Guid TeacherId { get; set; }
    public Guid? BaseEditToken { get; set; }
}

public class LogHomeworkProcessHttpRequest
{
    public string StudentId { get; set; } = string.Empty;
    public ProcessAction Action { get; set; }
    public string? Details { get; set; }
}

// ===== HTTP Response DTOs =====

public class HomeworkViewResponse
{
    public List<HomeworkAttachmentModel> Attachments { get; set; } = new();
    public int AssignmentVersion { get; set; }
    public bool HasSubmissions { get; set; }
    public int? PeriodDays { get; set; }
    public DateOnly? StartDate { get; set; }
    public Guid Id { get; set; }
    public string StudentId { get; set; } = string.Empty;
    public Guid? TeacherId { get; set; }
    public int Subject { get; set; }
    public string? Title { get; set; }
    public int Status { get; set; }
    public DateTimeOffset? Deadline { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? AssignedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string HomeworkType { get; set; } = "Normal";

    /// <summary>Referenced vocabulary learning plan; only non-null for VocabularyPlan homework.</summary>
    public Guid? PlanId { get; set; }

    public string? AssignmentInstructions { get; set; }
    public string? GradingType { get; set; }
    public decimal? MaxScore { get; set; }
    public HomeworkDetailViewResponse? Detail { get; set; }
}

public class HomeworkDetailViewResponse
{
    public List<string> ImagePaths { get; set; } = new();
    public string? Comments { get; set; }
    public string? AssignmentInstructions { get; set; }
    public string? SubmissionComments { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public int? Score { get; set; }
    public decimal? GradeValue { get; set; }
    public string? ReviewComments { get; set; }
    public Guid? ReviewedBy { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public List<HomeworkAnnotationViewResponse> Annotations { get; set; } = new();
}

public class HomeworkAnnotationViewResponse
{
    public Guid Id { get; set; }
    public string SourceImagePath { get; set; } = string.Empty;
    public Guid EditToken { get; set; }
    public string DocumentJson { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; }
}
