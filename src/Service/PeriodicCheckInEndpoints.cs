using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Exercita.Domain.Models;
using Exercita.Domain.Services;

namespace Exercita.Service;

public static class PeriodicCheckInEndpoints
{
    /// <summary>Maximum number of images one daily check-in submission may carry.</summary>
    private const int MaxDailySubmissionImageCount = 9;

    /// <summary>Lowest accepted timezone offset in minutes (UTC-12:00).</summary>
    private const int MinTimezoneOffsetMinutes = -720;

    /// <summary>Highest accepted timezone offset in minutes (UTC+14:00).</summary>
    private const int MaxTimezoneOffsetMinutes = 840;

    public static void MapPeriodicCheckInEndpoints(this WebApplication app)
    {
        // The BFF is the authorization boundary. This internal service trusts canonical inputs
        // injected by the BFF and therefore does not configure user JWT authentication.
        var admin = app.MapGroup("/api/admin/homework");
        var student = app.MapGroup("/api/student/homework");

        admin.MapPost("/periodic", CreatePeriodicTask);
        admin.MapGet("/{id:guid}/students-progress", GetStudentProgress);
        admin.MapGet("/{id:guid}/student-calendar", GetStudentCalendarForTeacher);

        student.MapGet("/{id:guid}/calendar", GetCalendar);
        student.MapPost("/{id:guid}/daily-submit", DailySubmit);
    }

    private static async Task<IResult> CreatePeriodicTask(
        [FromBody] CreatePeriodicTaskRequest request,
        HomeworkDomainService service, CancellationToken ct)
    {
        if (!request.TeacherId.HasValue || request.TeacherId.Value == Guid.Empty)
            return BadRequestEnvelope("HOMEWORK_TEACHER_ID_REQUIRED", "Teacher ID is required");

        try
        {
            var homeworkIds = await service.CreatePeriodicTaskAsync(
                request.StudentIds,
                request.TeacherId.Value,
                request.Subject,
                request.Title,
                request.PeriodDays,
                request.StartDate,
                request.AssignmentInstructions, request.Id, request.Attachments, ct);

            return Results.Ok(new { homework_ids = homeworkIds.ConvertAll(id => id.ToString()) });
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainException(ex);
        }
    }

    private static async Task<IResult> GetCalendar(
        Guid id, Guid studentId, HomeworkDomainService service, CancellationToken ct)
    {
        try
        {
            var calendar = await service.GetCalendarAsync(id, studentId, ct);
            return Results.Ok(calendar);
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainException(ex);
        }
    }

    private static async Task<IResult> DailySubmit(
        Guid id, [FromBody] DailySubmitRequest request, HomeworkDomainService service, CancellationToken ct)
    {
        if (request.ImagePaths == null || request.ImagePaths.Count == 0)
            return BadRequestEnvelope("HOMEWORK_IMAGE_OR_COMMENT_REQUIRED", "At least one image is required");
        if (request.ImagePaths.Count > MaxDailySubmissionImageCount)
            return BadRequestEnvelope("HOMEWORK_INVALID_IMAGE_COUNT", "At most nine images are allowed");

        // timezoneOffsetMinutes: minutes to add to UTC to get local time (positive east of UTC).
        // Valid timezone offsets range from -12:00 to +14:00 (-720 to +840 minutes).
        if (request.TimezoneOffsetMinutes < MinTimezoneOffsetMinutes || request.TimezoneOffsetMinutes > MaxTimezoneOffsetMinutes)
            return BadRequestEnvelope("HOMEWORK_INVALID_TIMEZONE", "Timezone offset is out of range");

        try
        {
            var submission = await service.DailySubmitAsync(
                id, request.StudentId, request.SubDate, request.ImagePaths, request.TimezoneOffsetMinutes, ct);
            return Results.Ok(new { success = true, data = submission });
        }
        catch (DuplicatePhotoException ex)
        {
            return Results.Conflict(new { success = false, ex.ErrorCode, ex.Message, ex.Positions, ex.UsedOn });
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainException(ex);
        }
    }

    private static async Task<IResult> GetStudentProgress(
        Guid id, Guid studentId, HomeworkDomainService service, CancellationToken ct)
    {
        if (studentId == Guid.Empty)
            return BadRequestEnvelope("HOMEWORK_STUDENT_IDS_REQUIRED", "Student ID is required");

        try
        {
            var progress = await service.GetStudentProgressAsync(id, studentId, ct);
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
        Guid id, Guid studentId, HomeworkDomainService service, CancellationToken ct)
    {
        if (studentId == Guid.Empty)
            return BadRequestEnvelope("HOMEWORK_STUDENT_IDS_REQUIRED", "Student ID is required");

        try
        {
            var calendar = await service.GetStudentCalendarForTeacherAsync(id, studentId, ct);
            return Results.Ok(calendar);
        }
        catch (HomeworkValidationException ex)
        {
            return MapDomainException(ex);
        }
    }

    private static IResult BadRequestEnvelope(string errorCode, string message)
        => Results.BadRequest(new { success = false, message, errorCode });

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
