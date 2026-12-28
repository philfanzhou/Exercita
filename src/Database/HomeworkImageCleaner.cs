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

    /// <summary>
    /// Marks rows whose physical deletion is in flight. Cleanup rows never count as upload
    /// reservations, so attachment writes ignore this marker.
    /// </summary>
    public static DateTimeOffset CleanupReservation => DateTimeOffset.MaxValue;

    public async Task<bool> CleanAsync(Guid? homeworkId = null, CancellationToken cancellationToken = default)
    {
        var query = db.HomeworkImageCleanup.AsQueryable();
        if (homeworkId.HasValue) query = query.Where(item => item.HomeworkId == homeworkId);
        var now = DateTimeOffset.UtcNow;
        var pending = await query.AsNoTracking().Where(item => item.NextAttemptAt == null || item.NextAttemptAt <= now)
            .OrderBy(item => item.CreatedAt).Take(MaxCleanupBatchSize).ToListAsync(cancellationToken);

        foreach (var candidate in pending.GroupBy(item => new { item.HomeworkId, item.StudentId }))
        {
            var ids = candidate.Select(item => item.Id).ToList();
            var reservedIds = new List<Guid>();
            var reservedPaths = new List<string>();

            // Phase 1: reserve the decision under the assignment lock and commit it before the
            // outbound Student call so no transaction or pooled connection spans the HTTP request.
            try
            {
                await db.LockAssignmentAsync(candidate.Key.HomeworkId, cancellationToken);
                var group = await query.Where(item => ids.Contains(item.Id)
                    && (item.NextAttemptAt == null || item.NextAttemptAt <= now)).ToListAsync(cancellationToken);
                if (group.Count == 0) { await db.SaveChangesAsync(cancellationToken); continue; }
                var paths = group.Select(item => item.ImagePath).Distinct().ToList();
                var referenced = await db.HomeworkAttachments.Where(a => paths.Contains(a.ImagePath!))
                    .Select(a => a.ImagePath).ToListAsync(cancellationToken);
                var removable = group.Where(item => !referenced.Contains(item.ImagePath)).ToList();
                // A retained reference supersedes this cleanup request; a future removal queues a new one.
                db.HomeworkImageCleanup.RemoveRange(group.Except(removable));
                if (removable.Count == 0) { await db.SaveChangesAsync(cancellationToken); continue; }
                foreach (var item in removable) item.NextAttemptAt = CleanupReservation;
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
                await ReleaseReservationAsync(candidate.Key.HomeworkId, reservedIds, CancellationToken.None);
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Keep the durable records; a later worker pass retries all paths idempotently.
                logger.LogWarning(ex, "Assignment image cleanup deferred for homework {HomeworkId}", candidate.Key.HomeworkId);
                await ReleaseReservationAsync(candidate.Key.HomeworkId, reservedIds, cancellationToken);
                continue;
            }

            // Phase 3: short transaction that re-checks references under the lock and removes the rows.
            try
            {
                await db.LockAssignmentAsync(candidate.Key.HomeworkId, cancellationToken);
                var current = await query.Where(item => reservedIds.Contains(item.Id)).ToListAsync(cancellationToken);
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
                await ReleaseReservationAsync(candidate.Key.HomeworkId, reservedIds, CancellationToken.None);
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await AbortAsync();
                logger.LogWarning(ex, "Assignment image cleanup deferred for homework {HomeworkId}", candidate.Key.HomeworkId);
                await ReleaseReservationAsync(candidate.Key.HomeworkId, reservedIds, cancellationToken);
            }
        }

        return !await query.AnyAsync(cancellationToken);
    }

    private async Task ReleaseReservationAsync(Guid homeworkId, List<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return;
        try
        {
            await db.LockAssignmentAsync(homeworkId, cancellationToken);
            var rows = await db.HomeworkImageCleanup.Where(item => ids.Contains(item.Id))
                .ToListAsync(cancellationToken);
            foreach (var item in rows)
                if (item.NextAttemptAt == CleanupReservation)
                    item.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(RetryDelayMinutes);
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
