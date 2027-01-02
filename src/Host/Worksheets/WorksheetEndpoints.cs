using System.Security.Cryptography;
using System.Text.Json;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Domain.Models;
using Exercita.Domain.Services;
using Exercita.Service;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Host.Worksheets;

public static class WorksheetEndpoints
{
    /// <summary>Lowest accepted worksheet subject code.</summary>
    private const int MinWorksheetSubject = 1;

    /// <summary>Highest accepted worksheet subject code.</summary>
    private const int MaxWorksheetSubject = 9;

    /// <summary>Largest number of characters accepted in a worksheet title.</summary>
    private const int MaxTitleLength = 100;

    /// <summary>Largest number of questions one worksheet may contain.</summary>
    private const int MaxQuestionCount = 100;

    /// <summary>Days a rendered preview stays valid before it expires.</summary>
    private const int PreviewExpiryDays = 1;

    public static void MapWorksheets(this WebApplication app)
    {
        var group = app.MapGroup("/api/homework/worksheets");
        group.MapPost("/previews", PreviewAsync);
        group.MapGet("/{id:guid}/preview", ReadPreviewAsync);
        group.MapGet("/{id:guid}/publication-state", PublicationStateAsync);
        group.MapPost("/{id:guid}/publish", PublishAsync);
        group.MapGet("/{id:guid}/download", DownloadAsync);
    }

    private static async Task<IResult> PreviewAsync(WorksheetPreviewRequest request, WorksheetRenderer renderer,
        WorksheetFiles files, HomeworkDbContext db, CancellationToken ct)
    {
        if (request.TeacherId == Guid.Empty || request.StudentId == Guid.Empty || request.Subject is < MinWorksheetSubject or > MaxWorksheetSubject ||
            string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > MaxTitleLength || request.Questions is not { Count: > 0 and <= MaxQuestionCount } ||
            request.Questions.Any(q => q == null || q.Id == Guid.Empty || q.Subject != request.Subject))
            return HomeworkHttpResponse.BadRequest("WORKSHEET_INVALID", "Invalid worksheet selection.");
        var questions = request.Questions.DistinctBy(q => q.Id).ToList();
        var sheet = new WorksheetEntity { Id = Guid.NewGuid(), TeacherId = request.TeacherId, StudentId = request.StudentId,
            Subject = request.Subject, Title = request.Title.Trim(), QuestionIds = questions.Select(q => q.Id).ToArray(),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(PreviewExpiryDays) };
        byte[] bytes;
        try { bytes = await renderer.RenderAsync(request with { Questions = questions, Title = sheet.Title }, ct); }
        catch (RendererBusyException)
        { return Results.Json(new { success = false, message = "正在排版的题单较多，请稍等片刻再试。" }, statusCode: 429); }
        catch (Exception e) when (!ct.IsCancellationRequested && e is InvalidDataException or OperationCanceledException or IOException)
        { return Results.Json(new { success = false, message = "题单生成失败，请检查题图和公式后重试。" }, statusCode: 422); }
        // Persist the cleanup reservation before uploading, including for a failed or interrupted PUT.
        db.Worksheets.Add(sheet);
        await db.SaveChangesAsync(ct);
        await files.PutAsync(sheet.ObjectKey, bytes, ct);
        sheet.ByteLength = bytes.Length;
        await db.SaveChangesAsync(ct);
        return HomeworkHttpResponse.Ok(new { worksheetId = sheet.Id, questionCount = questions.Count, byteLength = bytes.Length });
    }

    private static async Task<IResult> ReadPreviewAsync(Guid id, Guid teacherId, Guid studentId, int subject, HomeworkDbContext db,
        WorksheetFiles files, CancellationToken ct)
    {
        var sheet = await db.Worksheets.AsNoTracking().SingleOrDefaultAsync(w => w.Id == id && w.TeacherId == teacherId &&
            w.StudentId == studentId && w.Subject == subject && w.ExpiresAt > DateTimeOffset.UtcNow && w.ByteLength > 0, ct);
        return sheet == null ? Results.NotFound()
            : files.Download(sheet.ObjectKey, entityTag: WorksheetFiles.EntityTag(sheet.Id, sheet.ByteLength));
    }

    private static async Task<IResult> PublicationStateAsync(Guid id, Guid teacherId, Guid studentId, int subject,
        HomeworkDbContext db, CancellationToken ct)
    {
        var sheet = await db.Worksheets.AsNoTracking().SingleOrDefaultAsync(w => w.Id == id && w.TeacherId == teacherId &&
            w.StudentId == studentId && w.Subject == subject && w.ByteLength > 0, ct);
        if (sheet == null) return Results.NotFound();
        if (sheet.PublicationHash == null && sheet.ExpiresAt <= DateTimeOffset.UtcNow)
            return HomeworkHttpResponse.Conflict("WORKSHEET_EXPIRED", "预览已过期，请重新生成。");
        return HomeworkHttpResponse.Ok(new { published = sheet.PublicationHash != null });
    }

    private static async Task<IResult> PublishAsync(Guid id, CreateHomeworkHttpRequest request, HomeworkDbContext db,
        HomeworkDomainService service, CancellationToken ct)
    {
        await db.LockAssignmentAsync(id, ct);
        var sheet = await db.Worksheets.FindAsync([id], ct);
        if (sheet == null || sheet.ByteLength == 0 || !Guid.TryParse(request.StudentId, out var student) || student != sheet.StudentId ||
            !Guid.TryParse(request.TeacherId, out var teacher) || teacher != sheet.TeacherId || sheet.Subject != request.Subject ||
            sheet.Title != request.Title?.Trim() || request.Id != id) return Results.NotFound();
        // Attachment IDs are generated by the domain. Only hash the caller's stable assignment fields.
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { request.AssignmentInstructions,
            request.Deadline, request.GradingType, request.MaxScore, Attachments = request.Attachments?.Select(a => new { a.Kind, a.ImagePath, a.Url }) })));
        if (sheet.PublicationHash != null)
        {
            if (sheet.PublicationHash != hash || !await db.Homeworks.AnyAsync(h => h.Id == id && h.DeletedAt == null, ct))
                return HomeworkHttpResponse.Conflict("WORKSHEET_ALREADY_PUBLISHED", "This preview already belongs to another publication.");
            return HomeworkHttpResponse.Ok(new { homework_id = id });
        }
        if (sheet.ExpiresAt <= DateTimeOffset.UtcNow) return HomeworkHttpResponse.Conflict("WORKSHEET_EXPIRED", "预览已过期，请重新生成。");
        sheet.PublicationHash = hash;
        var homework = new HomeworkModel { Id = id, TeacherId = teacher, StudentId = student.ToString("D"),
            Title = sheet.Title, Subject = sheet.Subject, HomeworkType = HomeworkTypeConstants.Normal,
            GradingType = request.GradingType, MaxScore = request.MaxScore, Deadline = request.Deadline };
        try
        {
            // Both entities share the domain unit of work and the assignment transaction.
            await service.CreateHomeworkAsync(homework, null, request.AssignmentInstructions, request.Attachments, ct);
        }
        catch (HomeworkValidationException e) { return HomeworkHttpResponse.BadRequest(e.ErrorCode, e.Message); }
        return HomeworkHttpResponse.Ok(new { homework_id = id });
    }

    private static async Task<IResult> DownloadAsync(Guid id, Guid studentId, WorksheetFiles files,
        HomeworkDbContext db, CancellationToken ct)
    {
        var sheet = await db.Worksheets.AsNoTracking().SingleOrDefaultAsync(w => w.Id == id && w.StudentId == studentId &&
            w.PublicationHash != null && db.Homeworks.Any(h => h.Id == id && h.DeletedAt == null), ct);
        return sheet == null ? Results.NotFound()
            : files.Download(sheet.ObjectKey, sheet.Title + ".pdf", WorksheetFiles.EntityTag(sheet.Id, sheet.ByteLength));
    }
}
