using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Exercita.Database;
using Exercita.Host.Worksheets;

namespace Exercita.Host;

public interface IHomeworkPhotos
{
    Task<HttpResponseMessage> OpenAsync(string key, CancellationToken ct);
    Task<Guid> SaveAsync(Guid homework, string student, byte[] photo, CancellationToken ct);
    Task DeleteAsync(Guid homework, string student, string[] paths, CancellationToken ct);
}

public sealed class HomeworkImages(WorksheetFiles files, WorksheetRenderer renderer,
    ILogger<HomeworkImages> logger, ImageProcessing.OrientationFiles? orientation = null) : IHomeworkPhotos, IAssignmentDeletion
{
    internal const int MaxBytes = 15 * 1024 * 1024;
    private static readonly string[] Sizes = ["thumbnail", "small", "medium"];
    private IAmazonS3 Client => files.Client;
    private string Bucket => files.Bucket;
    private static string Stage(Guid id) => $"uploads/staging/{id:N}/upload.jpg";
    public static string Prefix(Guid homework, string student, bool assignment = false)
    {
        if (homework == Guid.Empty || !Guid.TryParse(student, out var owner) || owner == Guid.Empty)
            throw new ArgumentException("Missing homework or student identity.");
        return $"uploads/{(assignment ? "homework_assignments" : "homework")}/{homework:D}/{owner:D}/";
    }

    public static bool Valid(string? path)
    {
        if (path == null || path.Length > 160) return false;
        var parts = path.Split('/');
        return parts is ["uploads", "homework" or "homework_assignments", var homework, var student, var image]
            && Guid.TryParseExact(homework, "D", out var h) && h != Guid.Empty && h.ToString("D") == homework
            && Guid.TryParseExact(student, "D", out var s) && s != Guid.Empty && s.ToString("D") == student
            && image.Length == 36 && Guid.TryParseExact(image[..32], "N", out var p) && p != Guid.Empty
            && $"{p:N}.jpg" == image;
    }

    private async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        try { await Client.GetObjectMetadataAsync(Bucket, key, ct); return true; }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound) { return false; }
    }

    private async Task WriteAsync(string key, Stream input, string type, CancellationToken ct)
    {
        await Client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = Bucket, Key = key, InputStream = input, ContentType = type,
            UseChunkEncoding = false, AutoCloseStream = false
        }, ct);
    }

    public async Task<string> StageAsync(IFormFile file, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var key = Stage(id);
        await using var input = file.OpenReadStream();
        if (orientation != null)
        {
            if (file.Length is <= 0 or > 31457280) throw new InvalidDataException();
            var bytes = new byte[checked((int)file.Length)];
            await input.ReadExactlyAsync(bytes,ct);
            var mime = file.ContentType.ToLowerInvariant();
            await orientation.SubmitAsync(id,bytes,mime == "image/jpg" ? "image/jpeg" : mime,ct);
        }
        else await WriteAsync(key, input, file.ContentType, ct);
        return key;
    }

    public async Task<Guid> SaveAsync(Guid homework, string student, byte[] photo, CancellationToken ct)
    {
        var part = Guid.NewGuid();
        if (orientation != null)
        {
            var mime = new[]{"image/jpeg","image/png","image/webp","image/bmp","image/heif"}
                .FirstOrDefault(type => ImageProcessing.InputFormats.Matches(photo,type)) ?? throw new InvalidDataException();
            await orientation.SubmitAsync(part,photo,mime,ct);
            if (await PromoteAsync(homework,student,[part],false,ct) == null) throw new InvalidDataException();
            return part;
        }
        using var input = new MemoryStream(photo, false);
        await WriteAsync(Prefix(homework, student) + $"{part:N}.jpg", input, "image/jpeg", ct);
        return part;
    }

    // Part IDs are random, single-use upload capabilities. A retry must never replace a final object.
    public async Task<string[]?> PromoteAsync(Guid homework, string student, Guid[] parts, bool assignment, CancellationToken ct, bool defer = false)
    {
        var prefix = Prefix(homework, student, assignment);
        var keys = parts.Select(p => prefix + $"{p:N}.jpg").ToArray();
        var missing = new List<int>();
        var sources = parts.Select(Stage).ToArray();
        for (var i = 0; i < keys.Length; i++)
        {
            if (defer && orientation != null && await orientation.PreviewAsync(keys[i], null, ct) is { } reserved)
            {
                if (reserved.Failed) throw new InvalidDataException();
                continue;
            }
            if (await ExistsAsync(keys[i], ct)) continue;
            if (defer && orientation != null && await orientation.BindAsync(parts[i],keys[i],ct)) continue;
            if (orientation != null)
                sources[i] = await orientation.ResolveAsync(parts[i],ct) ?? sources[i];
            if (!await ExistsAsync(sources[i], ct)) return null;
            missing.Add(i);
        }
        foreach (var i in missing)
        {
            await Client.CopyObjectAsync(new CopyObjectRequest
            {
                SourceBucket = Bucket, DestinationBucket = Bucket,
                SourceKey = sources[i], DestinationKey = keys[i]
            }, ct);
        }
        // Leave the immutable copies available for a retry after a partial failure.
        if (!assignment)
            foreach (var i in missing)
            {
                if (orientation != null && sources[i] != Stage(parts[i])) await orientation.RetireAsync(parts[i],ct);
                else await files.DeleteAsync(Stage(parts[i]), ct);
            }
        return keys;
    }

    public async Task<HttpResponseMessage> OpenAsync(string key, CancellationToken ct)
    {
        if (!Valid(key)) throw new InvalidDataException("Invalid homework image.");
        var result = await Client.GetObjectAsync(Bucket, key, ct);
        if (result.Headers.ContentLength is <= 0 or > MaxBytes)
        {
            result.Dispose();
            throw new InvalidDataException("Invalid image length.");
        }
        return new PhotoResponse(result);
    }

    private sealed class PhotoResponse : HttpResponseMessage
    {
        private readonly GetObjectResponse source;
        public PhotoResponse(GetObjectResponse response)
        {
            source = response;
            Content = new StreamContent(source.ResponseStream);
            Content.Headers.ContentLength = source.Headers.ContentLength;
            Content.Headers.ContentType = new(response.Headers.ContentType == "image/png" ? "image/png" : "image/jpeg");
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) source.Dispose();
            base.Dispose(disposing);
        }
    }

    private static string Variant(string key, string size) => $"{key[..^4]}_{size}.jpg";

    public async Task<IResult> ReadAsync(string key, string? size, HttpContext http, CancellationToken ct)
    {
        // The teacher editor previews the short-lived receipt before an assignment exists.
        var staged = key.Split('/') is ["uploads", "staging", var part, "upload.jpg"] &&
            Guid.TryParseExact(part, "N", out var id) && id != Guid.Empty && key == Stage(id);
        if (!staged && !Valid(key)) return Results.NotFound();
        if (orientation != null)
        {
            var current = await orientation.PreviewAsync(key, staged ? Guid.ParseExact(key.Split('/')[2],"N") : null, ct);
            if (current != null)
            {
                if (current.Failed) return Results.UnprocessableEntity(new { errorCode = "HOMEWORK_INVALID_PHOTO" });
                key = current.Key;
                staged = true; // Never cache a thumbnail of a temporary version.
                if (current.Pending) http.Response.Headers["X-Image-Pending"] = "1";
            }
        }
        if (!await ExistsAsync(key, ct)) return Results.NotFound();
        var path = key;
        if (!staged && size != null && Sizes.Contains(size))
        {
            var variant = Variant(key, size);
            try
            {
                if (!await ExistsAsync(variant, ct))
                {
                    using var original = await OpenAsync(key, ct);
                    var bytes = await original.Content.ReadAsByteArrayAsync(ct);
                    var width = size == "thumbnail" ? 200 : size == "small" ? 400 : 800;
                    using var resized = new MemoryStream(await renderer.RunAsync(new { action = "thumbnail", bytes, width }, ct, quick: true));
                    await WriteAsync(variant, resized, "image/jpeg", ct);
                }
                path = variant;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Serving original after thumbnail failure ({Failure})", ex.GetType().Name);
            }
        }
        http.Response.Headers.CacheControl = "private, no-store";
        var contentType = (await Client.GetObjectMetadataAsync(Bucket,path,ct)).Headers.ContentType;
        return Results.Stream(async output =>
        {
            using var source = await Client.GetObjectAsync(Bucket, path, ct);
            await source.ResponseStream.CopyToAsync(output, ct);
        }, ImageProcessing.InputFormats.Supports(contentType) ? contentType : "image/jpeg");
    }

    public Task DeleteAsync(Guid homework, string student, string[] paths, CancellationToken ct) =>
        DeleteFilesAsync(homework, student, paths, false, ct);

    public Task DeleteAttachmentsAsync(Guid homework, string student, string[] paths, CancellationToken ct) =>
        DeleteFilesAsync(homework, student, paths, true, ct);

    private async Task DeleteFilesAsync(Guid homework, string student, string[] paths, bool assignment, CancellationToken ct)
    {
        var prefix = Prefix(homework, student, assignment);
        if (paths.Any(path => !Valid(path) || !path.StartsWith(prefix, StringComparison.Ordinal)))
            throw new InvalidDataException("Invalid image scope.");
        foreach (var path in paths)
        {
            if (orientation != null) await orientation.ReleaseAsync(path,ct);
            var keys = new List<string> { path };
            if (assignment)
            {
                var id = Guid.ParseExact(Path.GetFileNameWithoutExtension(path), "N");
                if (orientation != null) await orientation.RetireAsync(id,ct);
                keys.Add(Stage(id));
            }
            foreach (var key in keys)
            {
                foreach (var size in Sizes) await files.DeleteAsync(Variant(key, size), ct);
                await files.DeleteAsync(key, ct);
            }
        }
    }
}
