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
public static class NormalHttpEndpoints
{
    public static void MapNormalHttpEndpoints(this WebApplication app,
        Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>>? reviewFilter = null)
    {
        var group = app.MapGroup("/api/homework");

        void Protect(RouteHandlerBuilder route)
        {
            if (reviewFilter != null) route.AddEndpointFilter(reviewFilter);
        }

        group.MapPost("/", CreateAsync);
        Protect(group.MapGet("/{id:guid}", GetAsync));
        group.MapGet("/", ListAsync);
        group.MapPut("/{id:guid}", UpdateAsync);
        group.MapDelete("/{id:guid}", DeleteAsync);
        group.MapPost("/assignment-uploads", RegisterAssignmentUploadsAsync);
        Protect(group.MapPost("/{id:guid}/submit", SubmitAsync));
        Protect(group.MapPost("/{id:guid}/review", ReviewAsync));
        Protect(group.MapPost("/{id:guid}/annotations", SaveAnnotationAsync));
        app.MapGet("/api/admin/homework/teacher/tasks", GetTeacherTasksForStudentAsync);
    }

    // Internal reservation: unclaimed promoted images remain eligible for durable cleanup.
    private static async Task<IResult> RegisterAssignmentUploadsAsync(
        [FromBody] AssignmentUploadRequest request, HomeworkDomainService service, CancellationToken ct)
    {
        try
        {
            await service.RegisterAssignmentUploadsAsync(request.HomeworkId, request.StudentId,
                request.ActorId, request.ImagePaths ?? new(), ct);
            return HomeworkHttpResponse.Ok();
        }
        catch (HomeworkValidationException ex) { return MapDomainError(ex); }
    }

    private static async Task<IResult> CreateAsync(
        [FromBody] CreateHomeworkHttpRequest request,
        HomeworkDomainService service, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.StudentId))
            return HomeworkHttpResponse.BadRequest("HOMEWORK_STUDENT_IDS_REQUIRED", "缺少学生ID");

        if (!SubjectRange.IsValid(request.Subject))
            return HomeworkHttpResponse.BadRequest("HOMEWORK_INVALID_SUBJECT", $"学科值无效（有效范围：{SubjectRange.MinSubject}-{SubjectRange.MaxSubject}）");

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
                request.AssignmentInstructions ?? request.Comments, request.Attachments, ct);

            return HomeworkHttpResponse.Ok(new { homework_id = created.Id.ToString() });
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainError(ex);
        }
    }

    private static async Task<IResult> GetAsync(
        Guid id,
        [FromQuery] string? studentId,
        [FromQuery] Guid? teacherId,
        HomeworkDomainService service, CancellationToken ct)
    {
        var (homework, detail) = await service.GetHomeworkAsync(id, ct);
        if (homework == null)
            return HomeworkHttpResponse.NotFound("HOMEWORK_NOT_FOUND", "作业不存在");

        // When provided, studentId must match the homework owner.
        if (!string.IsNullOrEmpty(studentId) && homework.StudentId != studentId)
            return HomeworkHttpResponse.NotFound("HOMEWORK_NOT_FOUND", "作业不存在");
        // teacherId is retained as a compatibility query parameter only. Teacher authorization
        // is student-scoped and is enforced by the trusted Portal BFF, not by task creator ID.

        var annotations = await service.GetAnnotationsAsync(id, ct);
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
            Attachments = await service.GetAssignmentAttachmentsAsync(id, ct),
            AssignmentVersion = homework.AssignmentVersion,
            HasSubmissions = await service.HasSubmissionsAsync(homework, detail, ct),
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
                FailedPositions = detail.FailedPositions,
                ImagesPending = detail.ImagesPending,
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
        Guid id, [FromBody] SaveHomeworkAnnotationHttpRequest request, HomeworkDomainService service,
        CancellationToken ct)
    {
        try
        {
            var annotation = await service.SaveAnnotationAsync(
                id, request.SourceImagePath, request.DocumentJson,
                request.TeacherId, request.BaseEditToken, ct);
            return HomeworkHttpResponse.Ok(ToAnnotationView(annotation));
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainError(ex);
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

    private static async Task<IResult> ListAsync(
        [FromQuery] string? studentId,
        [FromQuery] int? subject,
        [FromQuery] int? status,
        [FromQuery] int? page,
        [FromQuery] int? size,
        [FromQuery] DateTimeOffset? createdFrom,
        [FromQuery] DateTimeOffset? createdBefore,
        HomeworkDomainService service, CancellationToken ct)
    {
        // Keep pagination normalization aligned with HomeworkDomainService.
        var normalizedPage = Paging.NormalizePage(page);
        var normalizedSize = Paging.NormalizeSize(size, Paging.DefaultListSize);

        try
        {
            var (items, totalCount, statusCounts) = await service.GetHomeworkListAsync(
                studentId ?? string.Empty,
                subject ?? 0,
                status ?? 0,
                normalizedPage,
                normalizedSize,
                createdFrom,
                createdBefore,
                ct);

            var totalPages = HomeworkHttpResponse.CalculateTotalPages(totalCount, normalizedSize);

            return HomeworkHttpResponse.Ok(new
            {
                items,
                statusCounts,
                pageMeta = new { page = normalizedPage, size = normalizedSize, totalCount, totalPages }
            });
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainError(ex);
        }
    }

    private static async Task<IResult> UpdateAsync(
        Guid id, [FromBody] UpdateHomeworkHttpRequest request,
        HomeworkDomainService service, CancellationToken ct)
    {
        var assignmentInstructions = request.AssignmentInstructions ?? request.Comments;
        try
        {
            var success = await service.UpdateAssignmentAsync(id, new HomeworkAssignmentUpdate
            {
                ActorId = request.ActorId,
                ExpectedVersion = request.ExpectedVersion,
                ConfirmResetForUpdatedAt = request.ConfirmResetForUpdatedAt,
                GradingType = request.GradingType,
                MaxScore = request.MaxScore,
                Title = request.Title,
                AssignmentInstructions = assignmentInstructions,
                Deadline = request.Deadline,
                ClearDeadline = request.ClearDeadline,
                StartDate = request.StartDate,
                PeriodDays = request.PeriodDays,
                Attachments = request.Attachments,
            }, ct);

            if (!success)
                return HomeworkHttpResponse.NotFound("HOMEWORK_NOT_FOUND", "作业不存在");

            return HomeworkHttpResponse.Ok();
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainError(ex);
        }
    }

    private static async Task<IResult> DeleteAsync(
        Guid id, HomeworkDomainService service, [FromQuery] Guid? actorId, CancellationToken ct)
    {
        try
        {
            var pending = await service.DeleteAssignmentAsync(id, actorId ?? Guid.Empty, ct);
            return pending == null
                ? HomeworkHttpResponse.NotFound("HOMEWORK_NOT_FOUND", "Homework not found")
                : HomeworkHttpResponse.Ok(new { cleanupPending = pending.Value });
        }
        catch (HomeworkValidationException ex) { return MapDomainError(ex); }
    }

    // The mapper for every Normal endpoint: the status comes from the stable error code,
    // following the table in docs/development/ErrorHandling.md.
    private static IResult MapDomainError(HomeworkValidationException ex) => ex.ErrorCode switch
    {
        "HOMEWORK_NOT_FOUND" => HomeworkHttpResponse.NotFound(ex.ErrorCode, ex.Message),
        "HOMEWORK_NOT_CREATOR" or "HOMEWORK_FORBIDDEN" => HomeworkHttpResponse.Forbidden(ex.ErrorCode, ex.Message),
        "HOMEWORK_ALREADY_SUBMITTED" or "HOMEWORK_CONFLICT" or "HOMEWORK_WINDOW_LOCKED"
            or "HOMEWORK_REVIEW_RESET_REQUIRED" => HomeworkHttpResponse.Conflict(ex.ErrorCode, ex.Message),
        _ => HomeworkHttpResponse.BadRequest(ex.ErrorCode, ex.Message),
    };

    private static async Task<IResult> SubmitAsync(
        Guid id, [FromBody] SubmitHomeworkHttpRequest request,
        HomeworkDomainService service, CancellationToken ct)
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
                request.Comments, ct, request.ReplaceFailed);

            if (!success)
                return HomeworkHttpResponse.NotFound("HOMEWORK_NOT_FOUND", "作业不存在或学生不匹配");

            return HomeworkHttpResponse.Ok();
        }
        catch (DuplicatePhotoException ex)
        {
            return Results.Conflict(new { success = false, ex.ErrorCode, ex.Message, ex.Positions, ex.UsedOn });
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainError(ex);
        }
    }

    private static async Task<IResult> ReviewAsync(
        Guid id, [FromBody] ReviewHomeworkHttpRequest request,
        HomeworkDomainService service, CancellationToken ct)
    {
        try
        {
            var success = await service.ReviewHomeworkAsync(
                id,
                request.ReviewerId,
                request.ReviewComments,
                request.GradeValue ?? request.Score,
                request.ExpectedVersion, ct);

            if (!success)
                return HomeworkHttpResponse.NotFound("HOMEWORK_NOT_FOUND", "作业不存在");

            return HomeworkHttpResponse.Ok();
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainError(ex);
        }
    }

    private static async Task<IResult> GetTeacherTasksForStudentAsync(
        [FromQuery] string? studentId,
        [FromQuery] int? subject,
        [FromQuery] int? status,
        [FromQuery] string? homeworkType,
        [FromQuery] int? page,
        [FromQuery] int? size,
        HomeworkDomainService service, CancellationToken ct)
    {
        var normalizedPage = Paging.NormalizePage(page);
        var normalizedSize = Paging.NormalizeSize(size, Paging.DefaultTeacherTaskSize);

        try
        {
            var (items, totalCount, statusCounts) = await service.GetStudentTasksAsync(
                studentId,
                subject ?? 0,
                status ?? 0,
                homeworkType,
                normalizedPage,
                normalizedSize, ct);
            var totalPages = HomeworkHttpResponse.CalculateTotalPages(totalCount, normalizedSize);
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
        catch (HomeworkValidationException ex)
        {
            return MapDomainError(ex);
        }
    }
}
