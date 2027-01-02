using Exercita.Domain.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Database.Repositories;

public sealed class UploadDigests(HomeworkDbContext db) : IUploadDigests
{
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
