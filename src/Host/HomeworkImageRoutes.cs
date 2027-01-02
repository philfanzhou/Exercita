using System.Security.Cryptography;
using System.Text;
using Amazon.S3;
using Exercita.Database;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Host;

internal static class HomeworkImageRoutes
{
    internal sealed record Batch(Guid HomeworkId, Guid StudentId, string[]? PartIds, string[]? ImagePaths);
    private const int MaxParts = 9;

    internal static bool Authorized(string? key, string? request) =>
        key is { Length: >= 32 } && !string.IsNullOrWhiteSpace(key) && request?.Length == key.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(request));

    internal static void MapHomeworkImages(this WebApplication app)
    {
        var group = app.MapGroup("/api/oss");
        group.AddEndpointFilter(async (ctx, next) =>
        {
            if (!Authorized(app.Configuration["HomeworkImages:Key"], ctx.HttpContext.Request.Headers["X-Homework-Images"].ToString()))
                return Results.Unauthorized();
            try { return await next(ctx); }
            catch (InvalidDataException) { return Results.BadRequest(); }
            catch (ImageProcessing.PendingImageException) { return Results.StatusCode(503); }
            catch (AmazonS3Exception ex)
            {
                app.Logger.LogWarning("Image store request failed ({Status})", (int)ex.StatusCode);
                return Results.StatusCode(503);
            }
        });
        var normalize = app.Configuration.GetValue<bool>("Orientation:Enabled");
        group.MapPost("/stage-image", async (HttpRequest request, HomeworkImages images, HomeworkDbContext db, CancellationToken ct) =>
        {
            if (!request.HasFormContentType) return Results.BadRequest();
            var file = (await request.ReadFormAsync(ct)).Files.GetFile("file");
            if (file == null || file.Length <= 0 || file.Length > (normalize ? 31457280 : HomeworkImages.MaxBytes))
                return Results.BadRequest();
            var mime = file.ContentType.ToLowerInvariant();
            if (mime != "image/jpg" && (normalize ? !ImageProcessing.InputFormats.Supports(mime) :
                mime is not ("image/jpeg" or "image/png" or "image/webp")))
                return Results.BadRequest();
            await using var original = file.OpenReadStream();
            var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(original, ct));
            var path = await images.StageAsync(file, ct);
            var part = Guid.ParseExact(path.Split('/')[2], "N");
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO homework_upload_digest(part_id,upload_sha256) VALUES ({part},{digest})", ct);
            return Results.Ok(new { success = true, data = new { success = true, stagingPath = path } });
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(31 * 1024 * 1024));
        group.MapPost("/homework-images/promote", (Batch batch, HomeworkImages images, HomeworkDbContext db, CancellationToken ct) =>
            PromoteAsync(batch, images, db, false, ct));
        group.MapPost("/homework-assignment-images/promote", (Batch batch, HomeworkImages images, HomeworkDbContext db, CancellationToken ct) =>
            PromoteAsync(batch, images, db, true, ct));
        group.MapGet("/homework-image-content", (string objectPath, string? size, HomeworkImages images,
            HttpContext http, CancellationToken ct) => images.ReadAsync(objectPath, size, http, ct));
        group.MapPost("/homework-images/delete", CompensateAsync);
    }

    private static async Task<IResult> PromoteAsync(Batch batch, HomeworkImages images, HomeworkDbContext db, bool assignment, CancellationToken ct)
    {
        if (batch.HomeworkId == Guid.Empty || batch.StudentId == Guid.Empty ||
            batch.PartIds is not { Length: > 0 and <= MaxParts } ||
            batch.PartIds.Any(p => !Guid.TryParseExact(p, "N", out var id) || id == Guid.Empty))
            return Results.BadRequest();
        var parts = batch.PartIds.Select(x => Guid.ParseExact(x, "N")).Distinct().ToArray();
        var invalid = await db.Database.SqlQuery<int>($"""
            SELECT n::int AS "Value" FROM unnest({parts}) WITH ORDINALITY v(part,n)
            JOIN image i ON i.image_id=v.part WHERE i.orientation_status='failed' ORDER BY n
            """).ToArrayAsync(ct);
        if (invalid.Length > 0)
            return Results.UnprocessableEntity(new { success = false, errorCode = "HOMEWORK_INVALID_PHOTO", positions = invalid });
        var paths = await images.PromoteAsync(batch.HomeworkId, batch.StudentId.ToString(), parts, assignment, ct, defer: true);
        if (paths != null)
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE homework_upload_digest SET promoted=true WHERE part_id=ANY({parts}) AND NOT promoted", ct);
        return paths == null ? Results.BadRequest(new { success = false, message = "Missing staged image" })
            : Results.Ok(new { success = true, data = new { success = true, imagePaths = paths } });
    }

    private static async Task<IResult> CompensateAsync(Batch batch, HomeworkImages images, HomeworkDbContext db,
        CancellationToken ct)
    {
        if (batch.HomeworkId == Guid.Empty || batch.StudentId == Guid.Empty ||
            batch.ImagePaths is not { Length: > 0 and <= MaxParts } paths) return Results.BadRequest();
        var id = batch.HomeworkId;
        var student = batch.StudentId.ToString();
        var prefix = HomeworkImages.Prefix(id, student);
        if (paths.Any(p => !HomeworkImages.Valid(p) || !p.StartsWith(prefix, StringComparison.Ordinal)))
            return Results.BadRequest();
        // A failed response can also mean the original submission committed and a retry failed.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await PhotoReviews.ReviewRoutes.LockAsync(db, id, ct);
        var detail = await db.HomeworkDetails.Where(d => d.HomeworkId == id).Select(d => d.ImagePaths).ToListAsync(ct);
        var daily = await db.HomeworkDailySubmissions.Where(d => d.HomeworkId == id).Select(d => d.ImagePaths).ToListAsync(ct);
        var annotations = await db.HomeworkAnnotations.Where(a => a.HomeworkId == id).Select(a => a.SourceImagePath).ToListAsync(ct);
        if (await db.PracticeDocuments.AnyAsync(p => p.Id == id, ct)) return Results.Conflict();
        var unreferenced = paths.Except(detail.Concat(daily).SelectMany(x => x)).Except(annotations).ToArray();
        await images.DeleteAsync(id, student, unreferenced, ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new { success = true });
    }
}
