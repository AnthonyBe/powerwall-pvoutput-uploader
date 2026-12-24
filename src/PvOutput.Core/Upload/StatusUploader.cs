using System.Globalization;
using Microsoft.Extensions.Logging;
using PvOutput.Core.Config;
using PvOutput.Core.Model;
using PvOutput.Core.Storage;

namespace PvOutput.Core.Upload;

/// <summary>
/// The upload half of the Java Controller: holds unsent statuses, sends them in batches, retries failures and records
/// accepted slots in the sent ledger. Thread-safe: readings arrive from the poller, Tick runs on the upload loop.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>When PVOutput can't be reached or refuses the whole upload (outage, rate limit, API key), nothing is wrong with
/// the statuses, so they stay queued until they're sent or older than <c>MaxHistoryDays</c>.</item>
/// <item>When PVOutput rejects a batch (HTTP 400), smaller batches find the status it doesn't like. Only that one is
/// skipped. It isn't recorded as sent, so a restart tries it once more.</item>
/// <item>Each cycle makes one request at most, so finding a bad status can't use up PVOutput's hourly limit.</item>
/// </list>
/// </remarks>
public sealed class StatusUploader(
    IPvOutputApi api, SentLog sent, Slotting slotting, StatusFormatter formatter,
    PvOutputOptions options, ILogger logger)
{
    /// <summary>The usual time between upload cycles, and so between the first tries.</summary>
    public static readonly TimeSpan Cycle = TimeSpan.FromMinutes(1);

    /// <summary>The time between tries when trying every minute won't help.</summary>
    public static readonly TimeSpan LongRetry = TimeSpan.FromMinutes(5);

    private readonly SortedDictionary<DateTime, Pending> _pending = [];
    private readonly Lock _gate = new();
    private int _failuresInARow;
    private DateTime? _retryAt;

    // While looking for a status that PVOutput rejects: how many to send at once, and the last slot it could be in.
    private int? _searchSize;
    private DateTime _searchUntil;

    private sealed class Pending(Status status)
    {
        public Status Status { get; set; } = status;
        public int TimesUnconfirmed { get; set; }
    }

    public int PendingCount { get { lock (_gate) return _pending.Count; } }

    /// <summary>Queues a reading for its slot. A later reading in the same slot replaces an earlier unsent one.</summary>
    public bool Enqueue(Reading r)
    {
        var slot = slotting.SlotFor(r.Time);
        if (sent.Contains(slot) || !slotting.IsWithinEndTime(slot)) return false;
        lock (_gate)
        {
            if (_pending.TryGetValue(slot, out var p)) p.Status = new Status(slot, r);
            else _pending[slot] = new Pending(new Status(slot, r));
        }
        return true;
    }

    /// <summary>One upload cycle (the Java service ran one per minute).</summary>
    public async Task TickAsync(DateTime now, CancellationToken ct)
    {
        if (IsWaiting(now)) return;

        List<Pending> batch;
        lock (_gate)
        {
            var oldest = now.AddDays(-options.MaxHistoryDays);
            foreach (var stale in _pending.Keys.Where(k => k < oldest).ToList())
            {
                logger.LogWarning("Dropping {Slot:yyyy-MM-dd HH:mm}: older than {Days} days", stale, options.MaxHistoryDays);
                _pending.Remove(stale);
            }

            batch = _pending.Values
                .Where(p => slotting.IsReady(p.Status.Slot, now))
                .Take(Math.Min(_searchSize ?? options.BatchSize, options.BatchSize))
                .ToList();
        }
        if (batch.Count == 0) return;

        var entries = batch.Select(p => formatter.Format(p.Status)).ToList();
        foreach (var e in entries) logger.LogInformation(">>> {Entry}", e);

        if (options.DryRun)
        {
            logger.LogInformation("Dry run: {Count} status(es) not sent", batch.Count);
            Complete(batch.Select(p => p.Status.Slot), markSent: false);
            return;
        }

        var result = await api.AddBatchStatusAsync(entries, ct);
        switch (result.Outcome)
        {
            case BatchOutcome.Success:
                Confirm(batch, result, now);
                break;
            case BatchOutcome.Rejected:
                Recovered();   // it answered, so the connection and API key are fine
                Reject(batch, result.Message, now);
                break;
            case BatchOutcome.Unauthorized:
                RetryLater(now, LongRetry, LogLevel.Error, $"PVOutput refused the API key or system id: {result.Message}");
                break;
            case BatchOutcome.RateLimited:
                RetryLater(now, LongRetry, LogLevel.Warning, $"PVOutput's rate limit is used up: {result.Message}");
                break;
            default:
                RetryLater(now, null, LogLevel.Warning, $"PVOutput couldn't be reached: {result.Message}");
                break;
        }
    }

    /// <summary>
    /// True until it's time to retry. A few seconds early counts, because timers aren't exact. So does a wait that's
    /// suddenly longer than it can be: the clock went back, for example when daylight saving ended.
    /// </summary>
    private bool IsWaiting(DateTime now) =>
        _retryAt is { } at && at - now > TimeSpan.FromSeconds(5) && at - now <= LongRetry;

    private void Confirm(List<Pending> batch, BatchResult result, DateTime now)
    {
        logger.LogInformation("<<< {Response}", string.Join(';', result.Accepted.Select(kv =>
            kv.Key.ToString("yyyyMMdd,HH:mm", CultureInfo.InvariantCulture) + (kv.Value ? ",1" : ",0"))));

        var unconfirmed = batch.Where(p => !result.Accepted.ContainsKey(p.Status.Slot)).ToList();
        if (unconfirmed.Count == batch.Count)
        {
            // Not PVOutput's usual answer. It could be the sign-in page of a public network, for example.
            RetryLater(now, null, LogLevel.Warning, "PVOutput's reply didn't confirm any status");
            return;
        }

        Recovered();
        // Accepted (1) and not added (0, e.g. a duplicate) are both final.
        Complete(result.Accepted.Keys, markSent: true);
        if (batch[^1].Status.Slot >= _searchUntil) _searchSize = null;

        lock (_gate)
            foreach (var p in unconfirmed)
            {
                if (++p.TimesUnconfirmed < options.MaxRetriesHard) continue;
                logger.LogError("Giving up on {Slot:yyyy-MM-dd HH:mm}: PVOutput left it out of {Count} replies", p.Status.Slot, p.TimesUnconfirmed);
                _pending.Remove(p.Status.Slot);
            }
    }

    private void Reject(List<Pending> batch, string? message, DateTime now)
    {
        if (batch.Count > 1)
        {
            if (_searchSize is null) _searchUntil = batch[^1].Status.Slot;
            _searchSize = batch.Count / 2;
            logger.LogInformation("PVOutput rejected a batch of {Count}: {Message}. Looking for the status it doesn't accept, {Size} at a time from {Next:yyyy-MM-dd HH:mm}",
                batch.Count, message, _searchSize, now + Cycle);
            return;
        }
        logger.LogError("PVOutput rejected {Entry}: {Message}. Skipping it", formatter.Format(batch[0].Status), message);
        _searchSize = null;
        Complete([batch[0].Status.Slot], markSent: false);
    }

    /// <param name="wait">Null for every minute at first, then every 5 minutes after MaxRetriesSoft tries.</param>
    private void RetryLater(DateTime now, TimeSpan? wait, LogLevel firstLevel, string why)
    {
        _failuresInARow++;
        _retryAt = now + (wait ?? (_failuresInARow < options.MaxRetriesSoft ? Cycle : LongRetry));
        // Warnings also go to the Windows Event Log, so only the first of a run is one.
        logger.Log(_failuresInARow == 1 ? firstLevel : LogLevel.Information,
            "{Why}. {Count} status(es) stay queued. Trying again at {Retry:yyyy-MM-dd HH:mm}", why, PendingCount, _retryAt);
    }

    private void Recovered()
    {
        if (_failuresInARow > 0) logger.LogInformation("PVOutput is answering again after {Count} failed upload(s)", _failuresInARow);
        _failuresInARow = 0;
        _retryAt = null;
    }

    private void Complete(IEnumerable<DateTime> slots, bool markSent)
    {
        lock (_gate)
            foreach (var s in slots)
            {
                _pending.Remove(s);
                if (!markSent) continue;
                try { sent.MarkSent(s); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    logger.LogError("Couldn't record in status.log that {Slot:yyyy-MM-dd HH:mm} was sent, so a restart may send it again: {Message}", s, e.Message);
                }
            }
    }
}
