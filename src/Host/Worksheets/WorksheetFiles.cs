using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Exercita.Host.Worksheets;

public sealed class WorksheetFiles : IDisposable
{
    private readonly AmazonS3Client client;
    private readonly string bucket;

    public WorksheetFiles(IConfiguration config)
    {
        var storage = config.GetSection("Worksheets:Storage");
        string Required(string key) => storage[key] is { Length: > 0 } value ? value :
            throw new InvalidOperationException("Worksheet storage is not configured.");
        bucket = Required("Bucket");
        client = new AmazonS3Client(new BasicAWSCredentials(Required("AccessKey"), Required("SecretKey")),
            new AmazonS3Config { ServiceURL = Required("Endpoint"), ForcePathStyle = true, AuthenticationRegion = storage["Region"] ?? "us-east-1" });
    }

    public async Task PutAsync(string key, byte[] bytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        await client.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = key, InputStream = stream,
            ContentType = "application/pdf", UseChunkEncoding = false }, ct);
    }

    public async Task<byte[]> ReadAsync(string key, CancellationToken ct)
    {
        using var response = await client.GetObjectAsync(bucket, key, ct);
        using var buffer = new MemoryStream();
        await response.ResponseStream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    public Task DeleteAsync(string key, CancellationToken ct) => client.DeleteObjectAsync(bucket, key, ct);
    public void Dispose() => client.Dispose();
}
