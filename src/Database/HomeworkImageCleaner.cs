using System.Net.Http.Json;
using Exercita.Database.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Exercita.Domain.Repositories;

namespace Exercita.Database;

public class HomeworkImageCleaner(HomeworkDbContext db, HttpClient client, ILogger<HomeworkImageCleaner> logger)
    : IHomeworkImageCleaner
{
    private const int MaxCleanupBatchSize = 100;
    private const int RetryDelayMinutes = 1;
    private const int ClaimLeaseMinutes = 5;

    public async Task<bool> CleanAsync(Guid? homeworkId = null, CancellationToken cancellationToken = default)
    {
        var query = db.HomeworkImageCleanup.AsQueryable();
        if (homeworkId.HasValue) query = query.Where(item => item.HomeworkId == homeworkId);
        var now = DateTimeOffset.UtcNow;
        // A row is eligible when it is pending and due, or when its cleanup claim lease expired.
        var pending = await query.AsNoTracking()
            .Where(item => (item.ClaimId == null && (item.NextAttemptAt == null || item.NextAttemptAt <= now))
                || (item.ClaimId != null && item.LeaseUntil != null && item.LeaseUntil <= now))
            .OrderBy(item => item.CreatedAt).Take(MaxCleanupBatchSize).ToListAsync(cancellationToken);

        foreach (var candidate in pending.GroupBy(item => new { item.HomeworkId, item.StudentId }))
        {
            var ids = candidate.Select(item => item.Id).ToList();
            var claim = Guid.NewGuid();
            var reservedIds = new List<Guid>();
            var reservedPaths = new List<string>();

            // Phase 1: claim the cleanup decision under the assignment lock with an exact claim id
            // and a reclaimable lease, then commit before the outbound Student call so no
            // transaction or pooled connection spans the HTTP request.
            try
            {
                await db.LockAssignmentAsync(candidate.Key.HomeworkId, cancellationToken);
                // The lease starts when this group is claimed, not when the batch was selected: a
                // long degraded batch would otherwise claim late groups with an already expired lease.
                var claimNow = DateTimeOffset.UtcNow;
                var group = await query.Where(item => ids.Contains(item.Id)
                    && ((item.ClaimId == null && (item.NextAttemptAt == null || item.NextAttemptAt <= claimNow))
                        || (item.ClaimId != null && item.LeaseUntil != null && item.LeaseUntil <= claimNow)))
                    .ToListAsync(cancellationToken);
                if (group.Count == 0) { await db.SaveChangesAsync(cancellationToken); continue; }
                var paths = group.Select(item => item.ImagePath).Distinct().ToList();
                var referenced = await db.HomeworkAttachments.Where(a => paths.Contains(a.ImagePath!))
                    .Select(a => a.ImagePath).ToListAsync(cancellationToken);
                var removable = group.Where(item => !referenced.Contains(item.ImagePath)).ToList();
                // A retained reference supersedes this cleanup request; a future removal queues a new one.
                db.HomeworkImageCleanup.RemoveRange(group.Except(removable));
                if (removable.Count == 0) { await db.SaveChangesAsync(cancellationToken); continue; }
                foreach (var item in removable)
                {
                    item.ClaimId = claim;
                    item.LeaseUntil = claimNow.AddMinutes(ClaimLeaseMinutes);
                }
                reservedIds = removable.Select(item => item.Id).ToList();
                reservedPaths = removable.Select(item => item.ImagePath).Distinct().ToList();
                await db.SaveChangesAsync(cancellationToken);
                foreach (var item in removable) db.Entry(item).State = EntityState.Detached;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await AbortAsync();
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await AbortAsync();
                logger.LogWarning(ex, "Assignment image cleanup deferred for homework {HomeworkId}", candidate.Key.HomeworkId);
                continue;
            }

            // Phase 2: the outbound Student call runs without a transaction, lock or connection.
            try
            {
                using var response = await client.PostAsJsonAsync("api/oss/homework-assignment-images/delete", new
                {
                    homeworkId = candidate.Key.HomeworkId, studentId = candidate.Key.StudentId,
                    imagePaths = reservedPaths
                }, cancellationToken);
                response.EnsureSuccessStatusCode();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await ReleaseReservationAsync(candidate.Key.HomeworkId, reservedIds, claim, CancellationToken.None);
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Keep the durable records; a later worker pass retries all paths idempotently.
                logger.LogWarning(ex, "Assignment image cleanup deferred for homework {HomeworkId}", candidate.Key.HomeworkId);
                await ReleaseReservationAsync(candidate.Key.HomeworkId, reservedIds, claim, CancellationToken.None);
                continue;
            }

            // Phase 3: short transaction that re-checks references under the lock and removes the rows.
            try
            {
                await db.LockAssignmentAsync(candidate.Key.HomeworkId, cancellationToken);
                var current = await query.Where(item => reservedIds.Contains(item.Id) && item.ClaimId == claim)
                    .ToListAsync(cancellationToken);
                var currentPaths = current.Select(item => item.ImagePath).Distinct().ToList();
                if (currentPaths.Count > 0)
                {
                    var referencedNow = await db.HomeworkAttachments.Where(a => currentPaths.Contains(a.ImagePath!))
                        .Select(a => a.ImagePath).ToListAsync(cancellationToken);
                    if (current.Any(item => referencedNow.Contains(item.ImagePath)))
                        logger.LogWarning(
                            "Assignment image became referenced during cleanup for homework {HomeworkId}",
                            candidate.Key.HomeworkId);
                }
                // Referenced rows are superseded and unreferenced rows were deleted by the Student
                // call; either way the cleanup request leaves the queue.
                db.HomeworkImageCleanup.RemoveRange(current);
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await AbortAsync();
                await ReleaseReservationAsync(candidate.Key.HomeworkId, reservedIds, claim, CancellationToken.None);
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await AbortAsync();
                logger.LogWarning(ex, "Assignment image cleanup deferred for homework {HomeworkId}", candidate.Key.HomeworkId);
                await ReleaseReservationAsync(candidate.Key.HomeworkId, reservedIds, claim, CancellationToken.None);
            }
        }

        return !await query.AnyAsync(cancellationToken);
    }

    private async Task ReleaseReservationAsync(Guid homeworkId, List<Guid> ids, Guid claim,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return;
        try
        {
            await db.LockAssignmentAsync(homeworkId, cancellationToken);
            var rows = await db.HomeworkImageCleanup.Where(item => ids.Contains(item.Id) && item.ClaimId == claim)
                .ToListAsync(cancellationToken);
            foreach (var item in rows)
            {
                item.ClaimId = null;
                item.LeaseUntil = null;
                item.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(RetryDelayMinutes);
            }
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await AbortAsync();
            logger.LogWarning(ex, "Assignment image cleanup retry was not rescheduled for homework {HomeworkId}", homeworkId);
        }
    }

    private async Task AbortAsync()
    {
        await db.RollbackAssignmentTransactionAsync();
        foreach (var entry in db.ChangeTracker.Entries<HomeworkImageCleanupEntity>().ToList())
            entry.State = EntityState.Detached;
    }
}
