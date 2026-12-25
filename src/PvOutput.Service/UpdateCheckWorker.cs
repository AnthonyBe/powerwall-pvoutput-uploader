using PvOutput.Core.Updates;

namespace PvOutput.Service;

/// <summary>Checks for a new version at start-up and once a day, separately from the uploads so it can never hold them up.</summary>
public sealed class UpdateCheckWorker(UpdateChecker updates, ILogger<UpdateCheckWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var wait = await updates.CheckAsync(stoppingToken);
                await Task.Delay(wait, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // An exception here would stop the whole service, which a version check never justifies.
                logger.LogInformation("The check for a new version stopped until the service restarts: {Message}", e.Message);
                return;
            }
        }
    }
}
