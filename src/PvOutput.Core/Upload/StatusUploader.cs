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
/// <item>When PVOutput rejects a batch (HTTP 400) or confirms none of it, smaller batches find the status it doesn't
/// accept. That one is set aside so it can't hold up the others, and tried again by itself: PVOutput also answers 400 for
/// reasons that pass, such as being busy. It's given up after <c>MaxRetriesHard</c> tries, but not recorded as sent.</item>
/// <item>Each cycle makes one request at most, and slows down when nothing is accepted.</item>
/// </list>
/// </remarks>
public sealed class StatusUploader(
    IPvOutputApi api, SentLog sent, Slotting slotting, StatusFormatter formatter,
    PvOutputOptions options, ILogger logger)
{
    /// <summary>The usual time between upload cycles, and so between the first tries.</summary>
    public static readonly TimeSpan Cycle = TimeSpan.FromMinutes(1);

    /// <summary>The time between tries when trying every minute won't help. Also between tries of statuses set aside.</summary>
    public static readonly TimeSpan LongRetry = TimeSpan.FromMinutes(5);

    /// <summary>The time between tries of the same status, once it has been refused a few times.</summary>
    public static readonly TimeSpan SetAsideRetry = TimeSpan.FromMinutes(30);

    /// <summary>
    /// This many refused batches in a row means that PVOutput isn't accepting anything. Finding one bad status takes at
    /// most 7, from the largest batch of 100.
    /// </summary>
    private const int NothingAccepted = 8;

    private readonly SortedDictionary<DateTime, Pending> _pending = [];
    private readonly Lock _gate = new();
    private int _failuresInARow;
    private BatchOutcome? _lastFailure;
    private int _refusedInARow;
    private bool _warnedOfRefusal;   // since PVOutput last accepted something
    private DateTime? _retryAt;
    private DateTime? _nextSetAsideAt;

    // While looking for a status that PVOutput doesn't accept: how many to send at once, and the last slot it could be in.
    private int? _searchSize;
    private DateTime _searchUntil;

    private sealed class Pending(Status status)
    {
        public Status Status { get; set; } = status;
        public int TimesRefused { get; set; }
        public DateTime? RetryAt { get; set; }   // set while it's set aside
    }

    public int PendingCount { get { lock (_gate) return _pending.Count; } }

    /// <summary>Queues a reading for its slot. A later reading in the same slot replaces an earlier unsent one.</summary>
    public bool Enqueue(Reading r)
    {
        var slot = slotting.SlotFor(r.Time);
        if (!slotting.IsWithinEndTime(slot)) return false;
        lock (_gate)
        {
            if (sent.Contains(slot)) return false;
            if (_pending.TryGetValue(slot, out var p)) p.Status = new Status(slot, r);
            else _pending[slot] = new Pending(new Status(slot, r));
        }
        return true;
    }

    /// <summary>
    /// After a restart, queues the saved readings that PVOutput hasn't confirmed, because the queue itself is only in memory.
    /// It goes back as far as status.log does, up to <c>MaxHistoryDays</c>. Before that there's no telling what was sent,
    /// so only the last <c>CatchUpHours</c> are queued without a record.
    /// </summary>
    /// <returns>How many were queued, and from when.</returns>
    public (int Queued, DateTime Since) CatchUp(ReadingLog readings, DateTime now)
    {
        var since = now.AddHours(-options.CatchUpHours);
        var oldest = now.AddDays(-options.MaxHistoryDays);
        if (sent.Oldest is { } first && first < since) since = first > oldest ? first : oldest;

        var queued = 0;
        for (var day = DateOnly.FromDateTime(since); day <= DateOnly.FromDateTime(now); day = day.AddDays(1))
        {
            try { queued += readings.ReadDay(day).Count(r => r.Time >= since && Enqueue(r)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // One bad file mustn't stop the service from starting.
                logger.LogError("Couldn't read the saved readings of {Day:yyyy-MM-dd}. Any that weren't sent stay in the file, and are tried again when the service next starts: {Message}", day, e.Message);
            }
        }
        return (queued, since);
    }

    /// <summary>One upload cycle (the Java service ran one per minute).</summary>
    public async Task TickAsync(DateTime now, CancellationToken ct)
    {
        if (!IsDue(_retryAt, now, LongRetry)) return;

        List<Status> batch;
        lock (_gate)
        {
            var oldest = now.AddDays(-options.MaxHistoryDays);
            foreach (var stale in _pending.Keys.Where(k => k < oldest).ToList())
            {
                logger.LogWarning("Dropping {Slot:yyyy-MM-dd HH:mm}: older than {Days} days", stale, options.MaxHistoryDays);
                _pending.Remove(stale);
            }

            batch = _pending.Values
                .Where(p => p.RetryAt is null && slotting.IsReady(p.Status.Slot, now))
                .Take(Math.Min(_searchSize ?? options.BatchSize, options.BatchSize))
                .Select(p => p.Status)
                .ToList();
            if (batch.Count == 0 && NextSetAside(now) is { } alone)
            {
                batch = [alone.Status];
                _nextSetAsideAt = now + LongRetry;
            }
        }
        if (batch.Count == 0) return;

        var entries = batch.Select(formatter.Format).ToList();
        foreach (var e in entries) logger.LogInformation(">>> {Entry}", e);

        if (options.DryRun)
        {
            logger.LogInformation("Dry run: {Count} status(es) not sent", batch.Count);
            Complete(batch.Select(s => s.Slot), markSent: false);
            return;
        }

        var result = await api.AddBatchStatusAsync(entries, ct);
        switch (result.Outcome)
        {
            case BatchOutcome.Success:
                Answered();
                Confirm(batch, result, now);
                break;
            case BatchOutcome.Rejected:
                Answered();
                Refused(batch, $"PVOutput rejected it: {result.Message}", now);
                break;
            case BatchOutcome.Unauthorized:
                RetryLater(result.Outcome, now, LongRetry, LogLevel.Error, $"PVOutput refused the API key or system id: {result.Message}");
                break;
            case BatchOutcome.RateLimited:
                RetryLater(result.Outcome, now, LongRetry, LogLevel.Warning, $"PVOutput's rate limit is used up: {result.Message}");
                break;
            default:
                RetryLater(result.Outcome, now, null, LogLevel.Warning, $"PVOutput couldn't be reached: {result.Message}");
                break;
        }
    }

    /// <summary>
    /// True when it's time. A few seconds early counts, because timers aren't exact. So does a wait that's suddenly longer
    /// than it can be: the clock went back, for example when daylight saving ended.
    /// </summary>
    private static bool IsDue(DateTime? at, DateTime now, TimeSpan longest) =>
        at is not { } time || time - now <= TimeSpan.FromSeconds(5) || time - now > longest;

    /// <summary>A status set aside, if it's time to try one. Those refused least often go first, as they're likeliest to work.</summary>
    private Pending? NextSetAside(DateTime now) => !IsDue(_nextSetAsideAt, now, LongRetry) ? null
        : _pending.Values.Where(p => p.RetryAt is not null && IsDue(p.RetryAt, now, SetAsideRetry)).MinBy(p => (p.TimesRefused, p.RetryAt));

    private void Confirm(List<Status> batch, BatchResult result, DateTime now)
    {
        logger.LogInformation("<<< {Response}", string.Join(';', result.Accepted.Select(kv =>
            kv.Key.ToString("yyyyMMdd,HH:mm", CultureInfo.InvariantCulture) + (kv.Value ? ",1" : ",0"))));

        const string why = "PVOutput left it out of its reply";
        var unconfirmed = batch.Where(s => !result.Accepted.ContainsKey(s.Slot)).ToList();
        if (unconfirmed.Count == batch.Count)
        {
            Refused(batch, why, now);
            return;
        }

        _refusedInARow = 0;
        _warnedOfRefusal = false;
        // Accepted (1) and not added (0, e.g. a duplicate) are both final.
        Complete(result.Accepted.Keys, markSent: true);
        if (batch[^1].Slot >= _searchUntil) _searchSize = null;
        foreach (var s in unconfirmed) SetAside(s, why, now);
    }

    /// <summary>PVOutput answered, but took nothing from this batch.</summary>
    private void Refused(List<Status> batch, string why, DateTime now)
    {
        if (++_refusedInARow >= NothingAccepted) _retryAt = now + LongRetry;
        if (batch.Count == 1)
        {
            _searchSize = null;   // found it, so the rest can go in full batches again
            SetAside(batch[0], why, now);
            return;
        }
        if (_searchSize is null) _searchUntil = batch[^1].Slot;
        _searchSize = batch.Count / 2;
        logger.LogInformation("{Why}. Looking for the status it doesn't accept, {Size} at a time from {Next:yyyy-MM-dd HH:mm}",
            why, _searchSize, _retryAt ?? now + Cycle);
    }

    private void SetAside(Status status, string why, DateTime now)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(status.Slot, out var p)) return;
            if (++p.TimesRefused >= options.MaxRetriesHard)
            {
                logger.LogError("Giving up on {Entry} after {Count} tries. {Why}", formatter.Format(status), p.TimesRefused, why);
                _pending.Remove(status.Slot);
                return;
            }
            p.RetryAt = now + (p.TimesRefused <= 3 ? LongRetry : SetAsideRetry);
            logger.Log(p.TimesRefused == 1 && !_warnedOfRefusal ? LogLevel.Warning : LogLevel.Information,
                "{Entry} wasn't accepted. {Why}. It will be tried by itself, not before {Retry:yyyy-MM-dd HH:mm}", formatter.Format(status), why, p.RetryAt);
            _warnedOfRefusal = true;
        }
    }

    /// <param name="wait">Null for every minute at first, then every 5 minutes after MaxRetriesSoft tries.</param>
    private void RetryLater(BatchOutcome failure, DateTime now, TimeSpan? wait, LogLevel firstLevel, string why)
    {
        _failuresInARow++;
        _retryAt = now + (wait ?? (_failuresInARow < options.MaxRetriesSoft ? Cycle : LongRetry));
        // Warnings also go to the Windows Event Log, so a long outage only adds one. A different problem adds another.
        logger.Log(failure != _lastFailure ? firstLevel : LogLevel.Information,
            "{Why}. {Count} status(es) stay queued. Trying again at {Retry:yyyy-MM-dd HH:mm}", why, PendingCount, _retryAt);
        _lastFailure = failure;
    }

    private void Answered()
    {
        if (_failuresInARow > 0) logger.LogInformation("PVOutput is answering again after {Count} failed upload(s)", _failuresInARow);
        _failuresInARow = 0;
        _lastFailure = null;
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
                    logger.LogError("Couldn't record in status.log that {Slot:yyyy-MM-dd HH:mm} was sent. It's recorded with the next one that can be, but until then a restart may send it again: {Message}", s, e.Message);
                }
            }
    }
}
