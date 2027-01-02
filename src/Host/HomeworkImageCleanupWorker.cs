using Exercita.Domain.Repositories;
using Exercita.Database;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Host;

public sealed class HomeworkImageCleanupWorker(IServiceScopeFactory scopes, ILogger<HomeworkImageCleanupWorker> logger)
    : BackgroundService
{
    private const int CleanupIntervalSeconds = 30;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(CleanupIntervalSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IHomeworkImageCleaner>().CleanAsync(null, stoppingToken);
                var db = scope.ServiceProvider.GetRequiredService<HomeworkDbContext>();
                if (db.Database.IsNpgsql())
                    await db.Database.ExecuteSqlRawAsync("""
                        DELETE FROM homework_upload_digest d WHERE NOT promoted AND staged_at < now()-interval '2 days'
                        AND NOT EXISTS (SELECT FROM image i WHERE i.image_id=d.part_id)
                        """, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Assignment image cleanup will retry"); }
            try { if (!await timer.WaitForNextTickAsync(stoppingToken)) break; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
