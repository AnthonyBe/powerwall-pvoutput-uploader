using PvOutput.Core.Config;
using PvOutput.Core.Model;
using PvOutput.Core.Powerwall;
using PvOutput.Core.Storage;
using PvOutput.Core.Upload;

namespace PvOutput.Service;

/// <summary>
/// Replaces the Java Controller's two threads: a gateway poller (Thread-1) that writes the reading log,
/// and an upload loop (Thread-0) that runs once a minute.
/// </summary>
public sealed class PvOutputWorker(
    ServiceOptions settings, TimeZoneInfo zone, IPowerwallSource gateway, IPvOutputApi api,
    ReadingLog readingLog, StatusUploader uploader, ILogger<PvOutputWorker> log) : BackgroundService
{
    private DateTime Now => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var version = typeof(PvOutputWorker).Assembly.GetName().Version;
        log.LogInformation("*** Starting PVOutput Integration Service (.NET) v{Version}", version?.ToString(3));
        log.LogInformation("System {Sid}, {Direction}, poll {Poll}s, interval {Interval}-min, end {End}, logs [{Dir}], time zone {Zone}{Dry}",
            settings.PvOutput.SystemId, settings.Powerwall.Direction, settings.Powerwall.PollSeconds,
            settings.PvOutput.StatusIntervalMinutes, settings.PvOutput.EndTime, settings.LogDirectory, zone.Id,
            settings.PvOutput.DryRun ? " [DRY RUN]" : "");

        await CheckSystemAsync(stoppingToken);
        CatchUp();

        await Task.WhenAll(PollLoopAsync(stoppingToken), UploadLoopAsync(stoppingToken));
        log.LogInformation("*** Stopping PVOutput Integration Service");
    }

    private async Task CheckSystemAsync(CancellationToken stop)
    {
        if (settings.PvOutput.DryRun) return;
        try { log.LogInformation("PVOutput system: {System}", PvOutputClient.NameAndSize(await api.GetSystemAsync(stop))); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning("Could not read PVOutput system details, which doesn't affect uploads: {Message}", e.Message);
        }
    }

    /// <summary>Re-queue readings from the last CatchUpHours that PVOutput hasn't confirmed (Java: "Read N log entries").</summary>
    private void CatchUp()
    {
        var now = Now;
        var since = now.AddHours(-settings.PvOutput.CatchUpHours);
        var queued = 0;
        for (var day = DateOnly.FromDateTime(since); day <= DateOnly.FromDateTime(now); day = day.AddDays(1))
            foreach (var r in readingLog.ReadDay(day))
                if (r.Time >= since && uploader.Enqueue(r)) queued++;
        log.LogInformation("Catch-up: {Count} unsent status(es) queued from reading logs", queued);
    }

    private async Task PollLoopAsync(CancellationToken stop)
    {
        var parser = new PowerwallParser(settings.Powerwall, zone);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.Powerwall.PollSeconds));
        do
        {
            var nextPoll = Now.AddSeconds(settings.Powerwall.PollSeconds);
            try
            {
                var (aggregates, soe) = await gateway.FetchAsync(stop);
                var reading = parser.Parse(aggregates, soe, DateTimeOffset.UtcNow, w => log.LogWarning("{Warning}", w));
                if (reading is null) continue;
                if (Save(reading))
                {
                    log.LogInformation("Reading {Time:HH:mm:ss} power {Power} W", reading.Time, reading.Power);
                    uploader.Enqueue(reading);
                }
                else log.LogDebug("Gateway reading at {Time:HH:mm:ss} unchanged, skipped", reading.Time);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogError("Could not read data from gateway: {Message}. Trying again at {Next:yyyy-MM-dd HH:mm:ss}", e.Message, nextPoll); }
        }
        while (await NextTickAsync(timer, stop));
    }

    /// <summary>False if it's a repeat. A reading that can't be written to disk is still uploaded.</summary>
    private bool Save(Reading reading)
    {
        try { return readingLog.Append(reading); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogError("Couldn't save the reading in {Dir} (LogDirectory), so it's lost if the service stops before it's uploaded: {Message}", settings.LogDirectory, e.Message);
            return true;
        }
    }

    private async Task UploadLoopAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        // Short first delay so the first poll's status (and any catch-up) goes out promptly.
        try { await Task.Delay(TimeSpan.FromSeconds(10), stop); } catch (OperationCanceledException) { return; }
        do
        {
            try { await uploader.TickAsync(Now, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogError(e, "Upload cycle failed"); }
        }
        while (await NextTickAsync(timer, stop));
    }

    private static async Task<bool> NextTickAsync(PeriodicTimer timer, CancellationToken stop)
    {
        try { return await timer.WaitForNextTickAsync(stop); }
        catch (OperationCanceledException) { return false; }
    }
}
