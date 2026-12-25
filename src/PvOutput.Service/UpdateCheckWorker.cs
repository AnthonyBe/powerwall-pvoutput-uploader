using PvOutput.Core.Updates;

namespace PvOutput.Service;

/// <summary>Checks for a new version at start-up and once a day, separately from the uploads so it can never hold them up.</summary>
public sealed class UpdateCheckWorker(UpdateChecker updates, TimeZoneInfo zone, ILogger<UpdateCheckWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                wait = await updates.CheckAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // An exception here would stop the whole service, which a version check never justifies.
                logger.LogInformation("The check for a new version failed: {Message}. Trying again at {Retry:yyyy-MM-dd HH:mm}",
                    e.Message, TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow + UpdateChecker.Interval, zone));
                wait = UpdateChecker.Interval;
            }
            try { await Task.Delay(wait, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
