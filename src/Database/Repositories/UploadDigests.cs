using Exercita.Domain.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Database.Repositories;

public sealed class UploadDigests(HomeworkDbContext db) : IUploadDigests
{
    private sealed record Reservation(string Path, bool Failed);

    public Task LockAsync(Guid homework, CancellationToken ct) => db.LockAssignmentAsync(homework, ct);

    public async Task<Dictionary<string, bool>> PendingAsync(string[] paths, CancellationToken ct)
    {
        if (paths.Length == 0) return [];
        return await db.Database.SqlQuery<Reservation>($"""
            SELECT p.path AS "Path", i.orientation_status='failed' AS "Failed"
            FROM homework_image_promotion p JOIN image i ON i.image_id=p.part
            WHERE p.path=ANY({paths})
            """).ToDictionaryAsync(p => p.Path, p => p.Failed, ct);
    }

    public async Task ReleaseFailedAsync(string[] paths, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException();
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM homework_image_promotion p USING image i
            WHERE p.path=ANY({paths}) AND i.image_id=p.part AND i.orientation_status='failed'
            """, ct);
    }

    private sealed record Receipt(Guid Part, string Digest);

    public async Task<Dictionary<Guid, string>> ReadAsync(Guid[] parts, CancellationToken ct)
    {
        if (parts.Length == 0) return [];
        return await db.Database.SqlQuery<Receipt>($"""
            SELECT part_id AS "Part", upload_sha256 AS "Digest"
            FROM homework_upload_digest WHERE part_id=ANY({parts}) AND promoted
            """).ToDictionaryAsync(r => r.Part, r => r.Digest, ct);
    }
}
