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
                await CleanupBatchAsync(db, files, DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            { logger.LogWarning("Worksheet cleanup will retry after {ErrorType}", e.GetType().Name); }
        }
    }

    /// <summary>
    /// Removes one batch of expired or orphaned worksheet objects. Each object is deleted only
    /// while the assignment lock is held after the cleanup predicate is re-verified, so a
    /// publication that commits after the expiry boundary cannot lose its object.
    /// </summary>
    public async Task CleanupBatchAsync(HomeworkDbContext db, WorksheetFiles files, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var candidates = await db.Worksheets.AsNoTracking()
            .Where(w => (w.PublicationHash == null && w.ExpiresAt <= now) ||
                (w.PublicationHash != null && !db.Homeworks.Any(h => h.Id == w.Id && h.DeletedAt == null)))
            .OrderBy(w => w.ExpiresAt).Take(CleanupBatchSize).Select(w => w.Id).ToListAsync(cancellationToken);
        foreach (var id in candidates)
        {
            try
            {
                await db.LockAssignmentAsync(id, cancellationToken);
                var sheet = await db.Worksheets.FirstOrDefaultAsync(w => w.Id == id &&
                    ((w.PublicationHash == null && w.ExpiresAt <= now) ||
                     (w.PublicationHash != null && !db.Homeworks.Any(h => h.Id == w.Id && h.DeletedAt == null))),
                    cancellationToken);
                if (sheet == null)
                {
                    await db.RollbackAssignmentTransactionAsync();
                    continue;
                }
                await files.DeleteAsync(sheet.ObjectKey, cancellationToken);
                db.Worksheets.Remove(sheet);
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await db.RollbackAssignmentTransactionAsync();
                throw;
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                await db.RollbackAssignmentTransactionAsync();
                db.ChangeTracker.Clear();
                logger.LogWarning("Worksheet object cleanup will retry for {WorksheetId} after {ErrorType}",
                    id, e.GetType().Name);
            }
        }
    }
}
