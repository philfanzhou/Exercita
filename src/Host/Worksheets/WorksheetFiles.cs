using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Net.Http.Headers;

namespace Exercita.Host.Worksheets;

public class WorksheetFiles : IDisposable
{
    private readonly AmazonS3Client client;
    private readonly string bucket;
    internal IAmazonS3 Client => client;
    internal string Bucket => bucket;
    private readonly SemaphoreSlim? downloads;

    public WorksheetFiles(IConfiguration config)
    {
        var storage = config.GetSection("Worksheets:Storage");
        string Required(string key) => storage[key] is { Length: > 0 } value ? value :
            throw new InvalidOperationException("Worksheet storage is not configured.");
        bucket = Required("Bucket");
        if (config.GetValue<int?>("Oss:DownloadConcurrency") is int limit)
            downloads = new SemaphoreSlim(limit, limit);
        client = new AmazonS3Client(new BasicAWSCredentials(Required("AccessKey"), Required("SecretKey")),
            new AmazonS3Config { ServiceURL = Required("Endpoint"), ForcePathStyle = true, AuthenticationRegion = storage["Region"] ?? "us-east-1" });
    }

    public async Task PutAsync(string key, byte[] bytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        await client.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = key, InputStream = stream,
            ContentType = "application/pdf", UseChunkEncoding = false }, ct);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        try { await client.GetObjectMetadataAsync(bucket, key, ct); return true; }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { return false; }
    }

    // Repractice must validate the complete file digest before rendering or returning it.
    public async Task<byte[]> ReadAsync(string key, CancellationToken ct)
    {
        using var response = await client.GetObjectAsync(bucket, key, ct);
        if (response.Headers.ContentLength is > 0 and <= 64 * 1024 * 1024)
        {
            var data = new byte[(int)response.Headers.ContentLength];
            await response.ResponseStream.ReadExactlyAsync(data, ct);
            if (await response.ResponseStream.ReadAsync(new byte[1], ct) != 0)
                throw new InvalidDataException("Unexpected worksheet length.");
            return data;
        }

        // Unknown or unusually large lengths must not trigger speculative allocations.
        using var buffer = new MemoryStream();
        await response.ResponseStream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    // Strong validator for the immutable object written once per worksheet ID.
    public static EntityTagHeaderValue EntityTag(Guid worksheetId, int byteLength) =>
        new($"\"{worksheetId:N}-{byteLength}\"");

    public IResult Download(string key, string? fileName = null, EntityTagHeaderValue? entityTag = null) =>
        new WorksheetDownload(client, bucket, key, fileName, entityTag, downloads);

    private sealed class WorksheetDownload(IAmazonS3 storage, string bucketName, string objectKey, string? fileName,
        EntityTagHeaderValue? entityTag, SemaphoreSlim? slots) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            if (entityTag != null)
            {
                context.Response.Headers.ETag = entityTag.ToString();
                context.Response.Headers.CacheControl = "private, max-age=0, must-revalidate";
                var ifNoneMatch = context.Request.GetTypedHeaders().IfNoneMatch;
                if (ifNoneMatch.Any(tag => tag.Tag == "*" || tag.Tag == entityTag.Tag))
                {
                    context.Response.StatusCode = StatusCodes.Status304NotModified;
                    return;
                }
            }
            var ct = context.RequestAborted;
            if (slots != null) await slots.WaitAsync(ct);
            try
            {
                using var response = await storage.GetObjectAsync(bucketName, objectKey, ct);
                if (response.ContentLength >= 0) context.Response.ContentLength = response.ContentLength;
                await Results.Stream(response.ResponseStream, "application/pdf", fileName).ExecuteAsync(context);
            }
            finally { slots?.Release(); }
        }
    }

    public virtual Task DeleteAsync(string key, CancellationToken ct) => client.DeleteObjectAsync(bucket, key, ct);
    public void Dispose()
    {
        downloads?.Dispose();
        client.Dispose();
    }
}
