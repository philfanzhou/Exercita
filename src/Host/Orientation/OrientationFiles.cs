using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Exercita.Host.Worksheets;
using Npgsql;

namespace ImageProcessing;

// Staging receipts use the existing part ID. Only completed files can be copied to immutable homework paths.
public sealed class OrientationFiles(WorksheetFiles files, IConfiguration config, NpgsqlDataSource source)
{
    private static string Key(Guid part, Guid file) => $"uploads/staging/{part:N}/{file:N}";

    internal async Task<string> SignAsync(ImageAttempt a, int seconds, CancellationToken ct)
    {
        if (a.Key != Key(a.Id,a.File)) throw new InvalidDataException();
        var settings = config.GetSection("Worksheets:Storage");
        using var signer = new AmazonS3Client(new BasicAWSCredentials(settings["AccessKey"],settings["SecretKey"]),
            new AmazonS3Config { ServiceURL = config["Orientation:S3Origin"] ?? settings["Endpoint"],
                ForcePathStyle = true, AuthenticationRegion = settings["Region"] ?? "us-east-1" });
        return await signer.GetPreSignedURLAsync(new GetPreSignedUrlRequest
        {
            BucketName = files.Bucket, Key = a.Key, Verb = HttpVerb.GET,
            Protocol = signer.Config.ServiceURL.StartsWith("https:",StringComparison.OrdinalIgnoreCase) ? Protocol.HTTPS : Protocol.HTTP,
            Expires = DateTime.UtcNow.AddSeconds(seconds)
        }).WaitAsync(ct);
    }

    private async Task WriteAsync(string key, byte[] bytes, string mime, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes,false);
        await files.Client.PutObjectAsync(new PutObjectRequest { BucketName = files.Bucket, Key = key, InputStream = stream,
            ContentType = mime, UseChunkEncoding = false, IfNoneMatch = "*" },ct);
    }

    internal async Task SubmitAsync(Guid part, byte[] bytes, string mime, CancellationToken ct)
    {
        if (bytes.Length is 0 or > 31457280 || !InputFormats.Matches(bytes,mime)) throw new InvalidDataException();
        var file = Guid.NewGuid();
        var key = Key(part,file);
        await using (var cmd = source.CreateCommand("""
            WITH admitted AS (
                INSERT INTO image(image_id,current_file_id,orientation_status,orientation_started,orientation_operation)
                VALUES ($1,$2,'writing',now(),gen_random_uuid()) RETURNING image_id
            )
            INSERT INTO image_file(image_id,file_id,object_key,content_sha256,mime_type,byte_length)
            SELECT image_id,$2,$3,$4,$5,$6 FROM admitted
            """))
        {
            foreach (var value in new object[]{part,file,key,Convert.ToHexStringLower(SHA256.HashData(bytes)),mime,bytes.Length})
                cmd.Parameters.Add(new NpgsqlParameter { Value = value });
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await WriteAsync(key,bytes,mime,ct);
        await using var publish = source.CreateCommand("""
            UPDATE image SET orientation_status='pending',next_retry_at=now()
            WHERE image_id=$1 AND current_file_id=$2 AND orientation_status='writing'
            """);
        publish.Parameters.AddWithValue(part);
        publish.Parameters.AddWithValue(file);
        if (await publish.ExecuteNonQueryAsync(ct)!=1) throw new IOException();
    }

    internal async Task<Guid> StageAsync(ImageAttempt a, OutputInfo output, byte[] bytes, CancellationToken ct)
    {
        var file = Guid.NewGuid();
        var key = Key(a.Id,file);
        await using var cmd = source.CreateCommand("""
            INSERT INTO image_file(image_id,file_id,object_key,content_sha256,mime_type,byte_length,retired_at)
            VALUES ($1,$2,$3,$4,$5,$6,now())
            """);
        foreach (var value in new object[]{a.Id,file,key,output.Sha256,output.MediaType,bytes.Length})
            cmd.Parameters.Add(new NpgsqlParameter { Value = value });
        await cmd.ExecuteNonQueryAsync(ct);
        await WriteAsync(key,bytes,output.MediaType,ct);
        using var read = await files.Client.GetObjectAsync(files.Bucket,key,ct);
        if (read.Headers.ContentLength!=bytes.Length ||
            Convert.ToHexStringLower(await SHA256.HashDataAsync(read.ResponseStream,ct))!=output.Sha256)
            throw new IOException("Candidate verification failed.");
        return file;
    }

    internal Task<bool> BindAsync(Guid part, string path, CancellationToken ct) =>
        HomeworkPromotion.BindAsync(source,part,path,ct);

    internal Task<HomeworkPromotion.Preview?> PreviewAsync(string path, Guid? staged, CancellationToken ct) =>
        HomeworkPromotion.PreviewAsync(source,path,staged,ct);

    internal async Task ReleaseAsync(string path, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("DELETE FROM homework_image_promotion WHERE path=$1");
        cmd.Parameters.AddWithValue(path);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    internal async Task<string?> ResolveAsync(Guid part, CancellationToken ct)
    {
        for (int i=0; i<160; i++)
        {
            await using (var cmd = source.CreateCommand("""
                SELECT orientation_status,current_file_id FROM image WHERE image_id=$1
                """))
            {
                cmd.Parameters.AddWithValue(part);
                await using var row = await cmd.ExecuteReaderAsync(ct);
                if (!await row.ReadAsync(ct)) return null;
                switch (row.GetString(0))
                {
                    case "complete": return Key(part,row.GetGuid(1));
                    case "failed": throw new InvalidDataException();
                    case "discarded": return null;
                    case "retry": throw new PendingImageException();
                }
            }
            await Task.Delay(250,ct);
        }
        throw new PendingImageException();
    }

    internal async Task RetireAsync(Guid part,CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            UPDATE image SET orientation_status='discarded' WHERE image_id=$1 AND orientation_status='complete'
                AND NOT EXISTS(SELECT FROM homework_image_promotion WHERE part=$1)
            """);
        cmd.Parameters.AddWithValue(part);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    internal async Task CollectAsync(CancellationToken ct)
    {
        await using var expired = source.CreateCommand("""
            UPDATE image SET orientation_status='discarded'
            WHERE NOT EXISTS(SELECT FROM homework_image_promotion WHERE part=image.image_id)
                AND ((orientation_status IN ('failed','writing') AND orientation_started<now()-interval '1 hour')
                OR (orientation_status='complete' AND orientation_started<now()-interval '24 hours'))
            """);
        await expired.ExecuteNonQueryAsync(ct);
        var remove = new List<(Guid Part,Guid File)>();
        await using (var query = source.CreateCommand("""
            SELECT image_id,file_id FROM image_file JOIN image USING(image_id)
            WHERE orientation_status='discarded' OR
                (file_id<>current_file_id AND retired_at<now()-interval '1 hour')
            LIMIT 100
            """))
        await using (var rows = await query.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct)) remove.Add((rows.GetGuid(0),rows.GetGuid(1)));
        foreach (var (part,file) in remove)
        {
            await files.DeleteAsync(Key(part,file),ct);
            await using var del = source.CreateCommand("DELETE FROM image_file WHERE image_id=$1 AND file_id=$2");
            del.Parameters.AddWithValue(part);
            del.Parameters.AddWithValue(file);
            await del.ExecuteNonQueryAsync(ct);
        }
        await using var clean = source.CreateCommand("""
            DELETE FROM image i WHERE orientation_status='discarded'
            AND NOT EXISTS (SELECT FROM image_file f WHERE i.image_id=f.image_id)
            """);
        await clean.ExecuteNonQueryAsync(ct);
    }
}

internal sealed class PendingImageException : IOException;
