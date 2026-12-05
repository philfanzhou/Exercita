using Exercita.Database;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Host.Worksheets;

public sealed class WorksheetCleanup(IServiceScopeFactory scopes, ILogger<WorksheetCleanup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<HomeworkDbContext>();
                var now = DateTimeOffset.UtcNow;
                var candidates = db.Worksheets.Where(w => (w.PublicationHash == null && w.ExpiresAt <= now) ||
                    (w.PublicationHash != null && !db.Homeworks.Any(h => h.Id == w.Id && h.DeletedAt == null)));
                foreach (var id in await candidates.OrderBy(w => w.ExpiresAt).Select(w => w.Id).Take(100).ToListAsync(stoppingToken))
                {
                    await db.LockAssignmentAsync(id, stoppingToken);
                    var sheet = await candidates.SingleOrDefaultAsync(w => w.Id == id, stoppingToken);
                    if (sheet != null)
                    {
                        await scope.ServiceProvider.GetRequiredService<WorksheetFiles>().DeleteAsync(sheet.ObjectKey, stoppingToken);
                        db.Worksheets.Remove(sheet);
                    }
                    await db.SaveChangesAsync(stoppingToken);
                }
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            { logger.LogWarning("Worksheet cleanup will retry after {ErrorType}", e.GetType().Name); }
        }
    }
}
