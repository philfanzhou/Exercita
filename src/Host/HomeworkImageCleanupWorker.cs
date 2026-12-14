using Exercita.Domain.Repositories;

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
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Assignment image cleanup will retry"); }
            try { if (!await timer.WaitForNextTickAsync(stoppingToken)) break; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
