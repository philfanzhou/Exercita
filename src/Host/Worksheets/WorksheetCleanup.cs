using Exercita.Database;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Host.Worksheets;

public sealed class WorksheetCleanup(IServiceScopeFactory scopes, ILogger<WorksheetCleanup> logger) : BackgroundService
{
    /// <summary>Minutes between two cleanup passes over the worksheet table.</summary>
    private const int CleanupIntervalMinutes = 10;

    /// <summary>Number of worksheets removed by one cleanup pass.</summary>
    private const int CleanupBatchSize = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(CleanupIntervalMinutes));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<HomeworkDbContext>();
                var files = scope.ServiceProvider.GetRequiredService<WorksheetFiles>();
                var now = DateTimeOffset.UtcNow;
                var candidates = await db.Worksheets.AsNoTracking()
                    .Where(w => (w.PublicationHash == null && w.ExpiresAt <= now) ||
                        (w.PublicationHash != null && !db.Homeworks.Any(h => h.Id == w.Id && h.DeletedAt == null)))
                    .OrderBy(w => w.ExpiresAt).Take(CleanupBatchSize).ToListAsync(stoppingToken);
                if (candidates.Count == 0) continue;

                // Physical deletes run outside the transaction and advisory lock. Only objects
                // whose delete succeeded become candidates for the batched row deletion.
                var removedIds = new List<Guid>();
                foreach (var candidate in candidates)
                {
                    try
                    {
                        await files.DeleteAsync(candidate.ObjectKey, stoppingToken);
                        removedIds.Add(candidate.Id);
                    }
                    catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning("Worksheet object cleanup will retry for {WorksheetId} after {ErrorType}",
                            candidate.Id, e.GetType().Name);
                    }
                }
                if (removedIds.Count == 0) continue;

                // Lock every worksheet row in a stable order, re-check the same selection
                // predicate, then remove the rows in one batched save.
                foreach (var id in removedIds.OrderBy(id => id))
                    await db.LockAssignmentAsync(id, stoppingToken);
                var sheets = await db.Worksheets
                    .Where(w => removedIds.Contains(w.Id) &&
                        ((w.PublicationHash == null && w.ExpiresAt <= now) ||
                         (w.PublicationHash != null && !db.Homeworks.Any(h => h.Id == w.Id && h.DeletedAt == null))))
                    .ToListAsync(stoppingToken);
                db.Worksheets.RemoveRange(sheets);
                await db.SaveChangesAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            { logger.LogWarning("Worksheet cleanup will retry after {ErrorType}", e.GetType().Name); }
        }
    }
}
