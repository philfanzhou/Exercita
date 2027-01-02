using System.Security.Cryptography;
using Amazon.S3.Model;
using Exercita.Host.Worksheets;
using Npgsql;

namespace ImageProcessing;

// The logical path belongs to one homework. No unnormalized bytes are written to that path.
internal sealed class HomeworkPromotion(NpgsqlDataSource db, WorksheetFiles files,
    ILogger<HomeworkPromotion> logger) : BackgroundService
{
    internal static async Task<bool> BindAsync(NpgsqlDataSource source, Guid part, string path, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            WITH staged AS (SELECT image_id FROM image WHERE image_id=$1
                AND orientation_status IN ('pending','processing','retry','complete') FOR UPDATE)
            INSERT INTO homework_image_promotion(path,part)
                SELECT $2,image_id FROM staged ON CONFLICT(path) DO UPDATE SET part=excluded.part
                WHERE homework_image_promotion.part=excluded.part RETURNING part
            """);
        cmd.Parameters.AddWithValue(part);
        cmd.Parameters.AddWithValue(path);
        return await cmd.ExecuteScalarAsync(ct) is Guid;
    }

    internal sealed record Preview(string Key, bool Pending, bool Failed = false);

    internal static async Task<Preview?> PreviewAsync(NpgsqlDataSource source, string path, Guid? staged, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            SELECT f.object_key,i.orientation_status NOT IN ('complete','failed'),i.orientation_status='failed'
            FROM image i JOIN image_file f ON f.file_id=i.current_file_id AND f.image_id=i.image_id
            WHERE i.image_id=coalesce($1,(SELECT part FROM homework_image_promotion WHERE path=$2))
                AND i.orientation_status NOT IN ('discarded','writing')
            """);
        cmd.Parameters.Add(new NpgsqlParameter<Guid?> { TypedValue=staged, NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Uuid });
        cmd.Parameters.AddWithValue(path);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) ? new Preview(row.GetString(0),row.GetBoolean(1),row.GetBoolean(2)) : null;
    }

    internal static async Task ReconcileAsync(NpgsqlDataSource source, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            SELECT admit_submission(homework_id) FROM submission_readiness
                WHERE ticket IS NULL AND NOT protected AND submitted IS NOT NULL AND pages NOT IN ('','[]')
                    AND homework_ready(homework_id)
                ORDER BY submitted LIMIT 32 FOR UPDATE SKIP LOCKED
            """);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<bool> PublishAsync(CancellationToken ct)
    {
        await using var claim = db.CreateCommand("""
            WITH next AS (
                SELECT p.path,f.object_key,f.content_sha256,f.byte_length FROM homework_image_promotion p
                JOIN image i ON i.image_id=p.part JOIN image_file f ON f.file_id=i.current_file_id AND f.image_id=p.part
                WHERE p.due<=now() AND i.orientation_status='complete'
                ORDER BY p.due LIMIT 1 FOR UPDATE OF p SKIP LOCKED)
            UPDATE homework_image_promotion p SET due=now()+interval '90 seconds',token=gen_random_uuid()
                FROM next WHERE next.path=p.path RETURNING p.path,p.token,next.object_key,next.content_sha256,next.byte_length
            """);
        string path, key, digest;
        Guid token;
        long length;
        await using (var row = await claim.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct)) return false;
            path = row.GetString(0);
            token = row.GetGuid(1);
            key = row.GetString(2);
            digest = row.GetString(3);
            length = row.GetInt64(4);
        }
        await files.Client.CopyObjectAsync(new CopyObjectRequest
        {
            SourceBucket = files.Bucket, SourceKey = key, DestinationBucket = files.Bucket, DestinationKey = path
        }, ct);
        using var read = await files.Client.GetObjectAsync(files.Bucket,path,ct);
        if (read.Headers.ContentLength != length ||
            Convert.ToHexStringLower(await SHA256.HashDataAsync(read.ResponseStream,ct)) != digest)
            throw new IOException("The promoted image does not match its published revision.");
        await using var commit = db.CreateCommand("""
            DELETE FROM homework_image_promotion WHERE path=$1 AND token=$2 AND due>now()
            """);
        commit.Parameters.AddWithValue(path);
        commit.Parameters.AddWithValue(token);
        await commit.ExecuteNonQueryAsync(ct);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileAsync(db,stoppingToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(75));
                if (await PublishAsync(timeout.Token)) continue;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Homework image release will retry ({Type})",ex.GetType().Name);
            }
            await Task.Delay(1000,stoppingToken);
        }
    }
}
