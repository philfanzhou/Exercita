using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Exercita.Domain.Repositories;

namespace Exercita.Database;

public class HomeworkImageCleaner(HomeworkDbContext db, HttpClient client, ILogger<HomeworkImageCleaner> logger)
    : IHomeworkImageCleaner
{
    private const int MaxCleanupBatchSize = 100;
    private const int RetryDelayMinutes = 1;

    public async Task<bool> CleanAsync(Guid? homeworkId = null, CancellationToken cancellationToken = default)
    {
        var query = db.HomeworkImageCleanup.AsQueryable();
        if (homeworkId.HasValue) query = query.Where(item => item.HomeworkId == homeworkId);
        var now = DateTimeOffset.UtcNow;
        var pending = await query.AsNoTracking().Where(item => item.NextAttemptAt == null || item.NextAttemptAt <= now)
            .OrderBy(item => item.CreatedAt).Take(MaxCleanupBatchSize).ToListAsync(cancellationToken);
        foreach (var candidate in pending.GroupBy(item => new { item.HomeworkId, item.StudentId }))
        {
            await db.LockAssignmentAsync(candidate.Key.HomeworkId, cancellationToken);
            // Another worker or an upload retry may have replaced these rows while we waited.
            var ids = candidate.Select(item => item.Id).ToList();
            var group = await query.Where(item => ids.Contains(item.Id)
                && (item.NextAttemptAt == null || item.NextAttemptAt <= now)).ToListAsync(cancellationToken);
            try
            {
                var paths = group.Select(item => item.ImagePath).Distinct().ToList();
                var referenced = await db.HomeworkAttachments.Where(a => paths.Contains(a.ImagePath!))
                    .Select(a => a.ImagePath).ToListAsync(cancellationToken);
                var removable = group.Where(item => !referenced.Contains(item.ImagePath)).ToList();
                // A retained reference supersedes this cleanup request; a future removal queues a new one.
                db.HomeworkImageCleanup.RemoveRange(group.Except(removable));
                if (removable.Count == 0) { await db.SaveChangesAsync(cancellationToken); continue; }
                using var response = await client.PostAsJsonAsync("api/oss/homework-assignment-images/delete", new
                {
                    homeworkId = candidate.Key.HomeworkId, studentId = candidate.Key.StudentId,
                    imagePaths = removable.Select(item => item.ImagePath).Distinct().ToList()
                }, cancellationToken);
                response.EnsureSuccessStatusCode();
                db.HomeworkImageCleanup.RemoveRange(removable);
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Keep the durable records; a later worker pass retries all paths idempotently.
                logger.LogWarning(ex, "Assignment image cleanup deferred for homework {HomeworkId}", candidate.Key.HomeworkId);
                // A persistently failing group must not starve later work in the queue.
                foreach (var item in group)
                {
                    db.Entry(item).State = EntityState.Unchanged;
                    item.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(RetryDelayMinutes);
                }
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        return !await query.AnyAsync(cancellationToken);
    }
}
