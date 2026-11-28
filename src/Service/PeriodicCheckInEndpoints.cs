using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Exercita.Domain.Models;
using Exercita.Domain.Services;

namespace Exercita.Service;

public static class PeriodicCheckInEndpoints
{
    public static void MapPeriodicCheckInEndpoints(this WebApplication app)
    {
        // The BFF is the authorization boundary. This internal service trusts canonical inputs
        // injected by the BFF and therefore does not configure user JWT authentication.
        var admin = app.MapGroup("/api/admin/homework");
        var student = app.MapGroup("/api/student/homework");

        admin.MapPost("/periodic", CreatePeriodicTask);
        admin.MapGet("/{id:guid}/students-progress", GetStudentsProgress);
        admin.MapGet("/{id:guid}/student-calendar", GetStudentCalendarForTeacher);
        admin.MapGet("/teacher/periodic-tasks", GetTeacherPeriodicTasks);

        student.MapGet("/{id:guid}/calendar", GetCalendar);
        student.MapPost("/{id:guid}/daily-submit", DailySubmit);
    }

    private static async Task<IResult> CreatePeriodicTask(
        [FromBody] CreatePeriodicTaskRequest request,
        HomeworkDomainService service)
    {
        if (!request.TeacherId.HasValue || request.TeacherId.Value == Guid.Empty)
        {
            return Results.BadRequest(new
            {
                success = false,
                message = "Teacher ID is required",
                errorCode = "HOMEWORK_TEACHER_ID_REQUIRED",
            });
        }

        try
        {
            var homeworkIds = await service.CreatePeriodicTaskAsync(
                request.StudentIds,
                request.TeacherId.Value,
                request.Subject,
                request.Title,
                request.PeriodDays,
                request.StartDate,
                request.AssignmentInstructions, request.Id, request.Attachments);

            return Results.Ok(new { homework_ids = homeworkIds.ConvertAll(id => id.ToString()) });
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainException(ex);
        }
    }

    /// <summary>
    /// Returns PeriodicCheckIn task batches for the teacher identifier injected by the trusted BFF.
    /// One batch represents one assignment request rather than one list item per student.
    /// </summary>
    private static async Task<IResult> GetTeacherPeriodicTasks(
        [FromQuery] Guid teacherId,
        [FromQuery] int? subject,
        [FromQuery] int? page,
        [FromQuery] int? size,
        HomeworkDomainService service)
    {
        if (teacherId == Guid.Empty)
            return Results.BadRequest(new { success = false, message = "Teacher ID is required", errorCode = "HOMEWORK_TEACHER_ID_REQUIRED" });

        var resolvedSize = size is > 0 and <= 100 ? size.Value : 20;
        var resolvedPage = page ?? 1;

        try
        {
            var (items, totalCount) = await service.GetTeacherPeriodicTasksAsync(
                teacherId, subject ?? 0, resolvedPage, resolvedSize);

            var totalPages = resolvedSize > 0 ? (totalCount + resolvedSize - 1) / resolvedSize : 0;

            return Results.Ok(new
            {
                success = true,
                data = new
                {
                    items = items.ConvertAll(b => new
                    {
                        batchId = b.BatchId?.ToString(),
                        representativeHomeworkId = b.RepresentativeHomeworkId.ToString(),
                        title = b.Title,
                        subject = b.Subject,
                        startDate = b.StartDate.ToString("yyyy-MM-dd"),
                        periodDays = b.PeriodDays,
                        createdAt = b.CreatedAt.ToString("O"),
                        assignedAt = (b.AssignedAt ?? b.CreatedAt).ToString("O"),
                        studentCount = b.StudentCount,
                        homeworkType = b.HomeworkType,
                    }),
                    pageMeta = new
                    {
                        page = resolvedPage,
                        size = resolvedSize,
                        totalCount,
                        totalPages,
                    },
                },
            });
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainException(ex);
        }
    }

    private static async Task<IResult> GetCalendar(
        Guid id, Guid studentId, HomeworkDomainService service)
    {
        try
        {
            var calendar = await service.GetCalendarAsync(id, studentId);
            return Results.Ok(calendar);
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainException(ex);
        }
    }

    private static async Task<IResult> DailySubmit(
        Guid id, [FromBody] DailySubmitRequest request, HomeworkDomainService service)
    {
        // Server-side input validation: must not rely on the client alone.
        // imagePaths must contain at least one and at most nine entries.
        if (request.ImagePaths == null || request.ImagePaths.Count == 0)
            return Results.BadRequest(new { success = false, message = "At least one image is required", errorCode = "HOMEWORK_IMAGE_OR_COMMENT_REQUIRED" });
        if (request.ImagePaths.Count > 9)
            return Results.BadRequest(new { success = false, message = "At most nine images are allowed", errorCode = "HOMEWORK_INVALID_IMAGE_COUNT" });

        // timezoneOffsetMinutes: minutes to add to UTC to get local time (positive east of UTC).
        // Valid timezone offsets range from -12:00 to +14:00 (-720 to +840 minutes).
        const int minOffsetMinutes = -720;
        const int maxOffsetMinutes = 840;
        if (request.TimezoneOffsetMinutes < minOffsetMinutes || request.TimezoneOffsetMinutes > maxOffsetMinutes)
            return Results.BadRequest(new { success = false, message = "Timezone offset is out of range", errorCode = "HOMEWORK_INVALID_TIMEZONE" });

        try
        {
            var submission = await service.DailySubmitAsync(
                id, request.StudentId, request.SubDate, request.ImagePaths, request.TimezoneOffsetMinutes);
            return Results.Ok(new { success = true, data = submission });
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainException(ex);
        }
    }

    private static async Task<IResult> GetStudentsProgress(
        Guid id, Guid studentId, HomeworkDomainService service)
    {
        if (studentId == Guid.Empty)
            return Results.BadRequest(new { success = false, message = "Student ID is required", errorCode = "HOMEWORK_STUDENT_IDS_REQUIRED" });

        try
        {
            var progress = await service.GetStudentProgressAsync(id, studentId);
            return Results.Ok(progress);
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainException(ex);
        }
    }

    /// <summary>
    /// Returns one student's check-in calendar, including the images uploaded each day, for the
    /// trusted BFF. <paramref name="id"/> is the batch's representative homework; the student's
    /// own row is resolved inside the domain service.
    /// </summary>
    private static async Task<IResult> GetStudentCalendarForTeacher(
        Guid id, Guid studentId, HomeworkDomainService service)
    {
        if (studentId == Guid.Empty)
            return Results.BadRequest(new { success = false, message = "Student ID is required", errorCode = "HOMEWORK_STUDENT_IDS_REQUIRED" });

        try
        {
            var calendar = await service.GetStudentCalendarForTeacherAsync(id, studentId);
            return Results.Ok(calendar);
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainException(ex);
        }
    }

    /// <summary>
    /// Maps a structured <see cref="HomeworkValidationException"/> to an IResult using its
    /// stable <see cref="HomeworkValidationException.ErrorCode"/>. No message parsing required.
    /// </summary>
    private static IResult MapDomainException(HomeworkValidationException ex)
    {
        var envelope = new { success = false, message = ex.Message, errorCode = ex.ErrorCode };
        return ex.ErrorCode switch
        {
            "HOMEWORK_NOT_FOUND" => Results.NotFound(envelope),
            "HOMEWORK_NOT_OWNER" or "HOMEWORK_FORBIDDEN" or "HOMEWORK_NOT_TEACHER" or "HOMEWORK_TASK_NOT_OWNED" or "HOMEWORK_SUBJECT_NOT_ASSIGNED" or "HOMEWORK_STUDENT_NOT_MANAGED" => Results.Json(envelope, statusCode: 403),
            _ => Results.BadRequest(envelope),
        };
    }
}

// Request DTOs
public class CreatePeriodicTaskRequest
{
    public Guid? Id { get; set; }
    public List<HomeworkAttachmentModel>? Attachments { get; set; }
    public List<string> StudentIds { get; set; } = new();
    /// <summary>
    /// Internal teacher identifier injected by the trusted Teacher Portal BFF.
    /// This service does not parse or validate end-user JWT claims.
    /// </summary>
    public Guid? TeacherId { get; set; }
    public int Subject { get; set; }
    public string? Title { get; set; }
    public string? AssignmentInstructions { get; set; }
    public int PeriodDays { get; set; }
    public DateOnly StartDate { get; set; }
}

public class DailySubmitRequest
{
    public Guid StudentId { get; set; }
    public DateOnly SubDate { get; set; }
    public List<string> ImagePaths { get; set; } = new();
    public int TimezoneOffsetMinutes { get; set; }
}
