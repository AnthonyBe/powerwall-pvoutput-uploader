using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PvOutput.Core.Config;
using PvOutput.Core.Model;
using PvOutput.Core.Storage;
using PvOutput.Core.Upload;

namespace PvOutput.Core.Tests;

internal sealed class FakeApi : IPvOutputApi
{
    public List<IReadOnlyList<string>> Calls { get; } = [];
    public Func<IReadOnlyList<string>, BatchResult> Respond { get; set; } = AcceptAll;

    public static BatchResult AcceptAll(IReadOnlyList<string> entries) =>
        new(BatchOutcome.Success, PvOutputClient.ParseResponse(string.Join(';', entries.Select(e => e[..14] + ",1"))));

    public Task<BatchResult> AddBatchStatusAsync(IReadOnlyList<string> entries, CancellationToken ct) { Calls.Add(entries); return Task.FromResult(Respond(entries)); }
    public Task<string> GetSystemAsync(CancellationToken ct) => Task.FromResult("Test System,6930");
}

internal sealed class ListLogger : ILogger
{
    public List<string> Lines { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Add($"{logLevel} {formatter(state, exception)}");
}

public sealed class StatusUploaderTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeApi _api = new();
    private readonly PvOutputOptions _o = new() { ApiKey = "k", SystemId = 1, MaxRetriesSoft = 2, MaxRetriesHard = 4, BatchSize = 30 };
    private SentLog _sent;
    private static readonly DateTime T = new(2026, 12, 3, 10, 5, 33);

    public StatusUploaderTests() => _sent = new SentLog(Path.Combine(_dir.Path, "status.log"), DateTime.MinValue);
    public void Dispose() => _dir.Dispose();

    private StatusUploader Create(ILogger? log = null) => new(_api, _sent, new Slotting(5, 300, new TimeOnly(23, 55)),
        new StatusFormatter(Direction.In, true, true), _o, log ?? NullLogger.Instance);

    private static Reading At(DateTime t, int power = 100) => new() { Time = t, Power = power };

    [Fact]
    public async Task Sends_ready_status_and_records_it()
    {
        var u = Create();
        u.Enqueue(At(T));
        await u.TickAsync(T.AddSeconds(30), default);

        Assert.Single(_api.Calls);
        Assert.Equal("20261203,10:05,-1,-1,-1.0,100,-1000.0,-1.0,,,,,,", _api.Calls[0].Single());
        Assert.True(_sent.Contains(new DateTime(2026, 12, 3, 10, 5, 0)));
        Assert.Equal(0, u.PendingCount);
    }

    [Fact]
    public async Task Does_not_send_before_slot_time()
    {
        var u = Create();
        u.Enqueue(At(new DateTime(2026, 12, 3, 22, 29, 42))); // slot 22:30
        await u.TickAsync(new DateTime(2026, 12, 3, 22, 29, 50), default);
        Assert.Empty(_api.Calls);
        await u.TickAsync(new DateTime(2026, 12, 3, 22, 30, 50), default);
        Assert.Single(_api.Calls);
    }

    [Fact]
    public async Task Already_sent_and_after_end_time_slots_are_not_queued()
    {
        _sent.MarkSent(new DateTime(2026, 12, 3, 10, 5, 0));
        var u = Create();
        Assert.False(u.Enqueue(At(T)));
        Assert.False(u.Enqueue(At(new DateTime(2026, 12, 3, 23, 59, 44)))); // -> 00:00
        Assert.Equal(0, u.PendingCount);
    }

    [Fact]
    public async Task Connection_error_retries_next_cycle_then_succeeds()
    {
        var u = Create();
        u.Enqueue(At(T));
        _api.Respond = _ => BatchResult.Failed(BatchOutcome.ConnectionError, "Connect to pvoutput.org:80 timed out");
        await u.TickAsync(T.AddMinutes(1), default);
        Assert.Equal(1, u.PendingCount);

        _api.Respond = FakeApi.AcceptAll;
        await u.TickAsync(T.AddMinutes(2), default);
        Assert.Equal(0, u.PendingCount);
        Assert.Equal(2, _api.Calls.Count);
    }

    /// <summary>Runs the once-a-minute upload loop with a reading every 5 minutes, like the service does.</summary>
    private async Task<StatusUploader> Run(int minutes, Func<DateTime, IReadOnlyList<string>, BatchResult> pvOutput)
    {
        var u = Create();
        for (var m = 0; m < minutes; m++)
        {
            var now = T.AddMinutes(m);
            if (m % 5 == 0) u.Enqueue(At(now, 100 + m));
            _api.Respond = e => pvOutput(now, e);
            await u.TickAsync(now, default);
        }
        return u;
    }

    public static TheoryData<BatchOutcome> WholeUploadFailures => new(BatchOutcome.ConnectionError, BatchOutcome.Unauthorized, BatchOutcome.RateLimited);

    [Theory]
    [MemberData(nameof(WholeUploadFailures))]
    public async Task Long_outage_loses_nothing(BatchOutcome failure)
    {
        var end = T.AddHours(8);
        var u = await Run(9 * 60, (now, e) => now < end ? BatchResult.Failed(failure, "down") : FakeApi.AcceptAll(e));

        Assert.Equal(0, u.PendingCount);
        Assert.Equal(9 * 12, _sent.Count);
    }

    [Theory]
    [InlineData(BatchOutcome.ConnectionError, 13)]   // twice a minute apart (MaxRetriesSoft), then every 5 minutes
    [InlineData(BatchOutcome.RateLimited, 12)]       // every 5 minutes from the start
    [InlineData(BatchOutcome.Unauthorized, 12)]
    public async Task Failed_uploads_are_retried_every_5_minutes(BatchOutcome failure, int requestsInAnHour)
    {
        await Run(60, (_, _) => BatchResult.Failed(failure, "no"));
        Assert.Equal(requestsInAnHour, _api.Calls.Count);
    }

    [Fact]
    public async Task Batches_go_back_to_full_size_after_a_search_that_finds_nothing()
    {
        _o.BatchSize = 4;
        var u = Create();
        for (var i = 0; i < 12; i++) u.Enqueue(At(T.AddMinutes(5 * i)));
        _api.Respond = _ => BatchResult.Failed(BatchOutcome.Rejected, "400");   // only once
        await u.TickAsync(T.AddHours(2), default);
        _api.Respond = FakeApi.AcceptAll;
        for (var m = 1; m < 6; m++) await u.TickAsync(T.AddHours(2).AddMinutes(m), default);

        Assert.Equal([4, 2, 2, 4, 4], _api.Calls.Select(c => c.Count));
        Assert.Equal(12, _sent.Count);
    }

    private static Func<IReadOnlyList<string>, BatchResult> RejectPower(int power) => e =>
        e.Any(x => x.Contains($",{power},", StringComparison.Ordinal)) ? BatchResult.Failed(BatchOutcome.Rejected, "400") : FakeApi.AcceptAll(e);

    /// <summary>Queues a backlog with some bad statuses, then runs the upload loop.</summary>
    private async Task<StatusUploader> Backlog(int count, Func<int, bool> isBad, int minutes, Func<IReadOnlyList<string>, BatchResult> pvOutput, ILogger? log = null)
    {
        var u = Create(log);
        for (var i = 0; i < count; i++) u.Enqueue(At(T.AddMinutes(5 * i), isBad(i) ? 666 : 100));
        _api.Respond = pvOutput;
        await Tick(u, T.AddMinutes(5 * count), minutes);
        return u;
    }

    private static async Task Tick(StatusUploader u, DateTime from, int minutes)
    {
        for (var m = 0; m < minutes; m++) await u.TickAsync(from.AddMinutes(m), default);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(23)]
    public async Task One_rejected_status_does_not_hold_up_the_others(int bad)
    {
        var u = await Backlog(24, i => i == bad, 15, RejectPower(666));

        Assert.Equal(23, _sent.Count);
        Assert.Equal(1, u.PendingCount);   // set aside, and tried again by itself
        await Tick(u, T.AddHours(3), 90);
        Assert.Equal(0, u.PendingCount);   // given up after MaxRetriesHard tries
        Assert.False(_sent.Contains(new DateTime(2026, 12, 3, 10, 5, 0).AddMinutes(5 * bad)));
    }

    [Fact]
    public async Task Rejection_that_passes_loses_nothing()
    {
        // PVOutput can also answer 400 because it's busy.
        var u = await Run(60, (now, e) => now < T.AddMinutes(8) ? BatchResult.Failed(BatchOutcome.Rejected, "Load in progress") : FakeApi.AcceptAll(e));
        Assert.Equal(0, u.PendingCount);
        Assert.Equal(12, _sent.Count);
    }

    [Fact]
    public async Task When_everything_is_rejected_for_hours_requests_slow_down_and_nothing_is_lost()
    {
        _o.MaxRetriesHard = 40;
        var u = await Backlog(100, _ => true, 6 * 60, RejectPower(666));
        Assert.Equal(100, u.PendingCount);
        Assert.InRange(_api.Calls.Count, 6 * 12, 6 * 12 + 10);   // every 5 minutes after the first few

        _api.Respond = FakeApi.AcceptAll;
        await Tick(u, T.AddHours(15), 24 * 60);
        Assert.Equal(0, u.PendingCount);
        Assert.Equal(100, _sent.Count);
    }

    [Theory]
    [InlineData(1, 1)]     // each batch is one status
    [InlineData(30, 30)]   // a full batch of statuses that are never confirmed
    public async Task Statuses_left_out_of_replies_do_not_hold_up_the_others(int batchSize, int leftOut)
    {
        _o.BatchSize = batchSize;
        BatchResult LeaveOut(IReadOnlyList<string> e) =>
            new(BatchOutcome.Success, PvOutputClient.ParseResponse(string.Join(';', e.Where(x => !x.Contains(",666,", StringComparison.Ordinal)).Select(x => x[..14] + ",1"))));

        var u = await Backlog(60, i => i < leftOut, 12 * 60, LeaveOut);
        Assert.Equal(60 - leftOut, _sent.Count);
        await Tick(u, T.AddHours(20), 24 * 60);
        Assert.Equal(0, u.PendingCount);   // given up in the end
    }

    [Fact]
    public async Task Search_goes_on_after_an_outage_in_the_middle()
    {
        var calls = 0;
        await Backlog(8, i => i == 5, 40, e => ++calls is > 1 and < 6 ? BatchResult.Failed(BatchOutcome.ConnectionError, "down") : RejectPower(666)(e));
        Assert.Equal(7, _sent.Count);
    }

    [Fact]
    public async Task Status_that_cannot_be_recorded_is_not_sent_again_and_is_recorded_later()
    {
        var log = new ListLogger();
        var statusLog = Path.Combine(_dir.Path, "status.log");
        Directory.CreateDirectory(statusLog);   // a folder where the file should be, so writing fails
        var u = Create(log);
        u.Enqueue(At(T));
        await u.TickAsync(T.AddMinutes(1), default);
        Assert.Single(log.Lines, l => l.StartsWith("Error Couldn't record", StringComparison.Ordinal));

        Assert.False(u.Enqueue(At(T)));   // the gateway can repeat a reading
        await u.TickAsync(T.AddMinutes(2), default);
        Assert.Single(_api.Calls);

        Directory.Delete(statusLog);
        u.Enqueue(At(T.AddMinutes(5)));
        await u.TickAsync(T.AddMinutes(6), default);
        Assert.Equal(["20261203100500,0,1", "20261203101000,0,1"], File.ReadAllLines(statusLog));
    }

    [Theory]
    [InlineData(80, 80)]       // everything since the last one that was sent
    [InlineData(5, 23)]        // recent, so all of the last 24 hours is checked: every reading but the one that was sent
    [InlineData(null, 24)]     // no status.log: only CatchUpHours, so history isn't sent again
    [InlineData(400, 336)]     // PVOutput doesn't take anything older than MaxHistoryDays
    public void Restart_queues_what_was_not_sent(int? lastSentHoursAgo, int expected)
    {
        var now = new DateTime(2026, 12, 20, 12, 0, 0);
        var readings = HourlyReadings(now);
        if (lastSentHoursAgo is { } ago) _sent.MarkSent(now.AddHours(-ago).AddMinutes(-5));
        // Loaded like the service does, which leaves out what's too old to matter.
        _sent = new SentLog(Path.Combine(_dir.Path, "status.log"), now.AddDays(-_o.MaxHistoryDays));

        Assert.Equal(expected, Create().CatchUp(readings, now).Queued);
    }

    [Fact]
    public void Restart_also_queues_a_gap_before_the_last_status_that_was_sent()
    {
        // For example statuses that were still set aside when the service stopped.
        var now = new DateTime(2026, 12, 20, 12, 0, 0);
        var readings = HourlyReadings(now);
        for (var h = 100; h >= 0; h--)
            if (h is < 40 or > 60) _sent.MarkSent(now.AddHours(-h).AddMinutes(-5));

        Assert.Equal(21, Create().CatchUp(readings, now).Queued);
    }

    [Fact]
    public void Restart_queues_a_gap_right_after_the_cut_off()
    {
        var now = new DateTime(2026, 12, 20, 12, 2, 0);
        var readings = new ReadingLog(_dir.Path, "PW0");
        readings.Append(At(now.AddDays(-14).AddMinutes(4)));                  // slot 12:05, never sent
        _sent.MarkSent(new DateTime(2026, 12, 6, 12, 0, 0));                   // just before the cut-off
        _sent.MarkSent(new DateTime(2026, 12, 6, 12, 10, 0));
        _sent = new SentLog(Path.Combine(_dir.Path, "status.log"), now.AddDays(-14));

        Assert.Equal(1, Create().CatchUp(readings, now).Queued);
    }

    [Fact]
    public void Unreadable_file_does_not_stop_the_service_from_starting()
    {
        var log = new ListLogger();
        var now = new DateTime(2026, 12, 20, 12, 0, 0);
        var readings = HourlyReadings(now);
        _sent.MarkSent(now.AddDays(-3));
        using var locked = new FileStream(readings.PathFor(new DateOnly(2026, 12, 18)), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var (queued, _) = Create(log).CatchUp(readings, now);

        Assert.Equal(3 * 24 - 24, queued);
        Assert.Single(log.Lines, l => l.StartsWith("Error Couldn't read the saved readings in", StringComparison.Ordinal) && l.Contains("PW0-2026-12-18.log", StringComparison.Ordinal));
    }

    private ReadingLog HourlyReadings(DateTime now)
    {
        var readings = new ReadingLog(_dir.Path, "PW0");
        for (var h = 420; h >= 0; h--) readings.Append(At(now.AddHours(-h).AddMinutes(-5)));
        return readings;
    }

    [Fact]
    public async Task Only_the_first_of_a_run_of_refusals_is_a_warning()
    {
        var log = new ListLogger();
        await Backlog(60, _ => true, 12 * 60, RejectPower(666), log);
        Assert.Single(log.Lines, l => l.StartsWith("Warning", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Status_that_keeps_being_refused_is_one_warning_while_others_are_accepted()
    {
        _o.MaxRetriesHard = 40;
        var log = new ListLogger();
        var u = Create(log);
        _api.Respond = RejectPower(666);
        for (var m = 0; m < 10 * 60; m++)
        {
            if (m % 5 == 0) u.Enqueue(At(T.AddMinutes(m), m == 0 ? 666 : 100));
            await u.TickAsync(T.AddMinutes(m), default);
        }
        Assert.Single(log.Lines, l => l.StartsWith("Warning", StringComparison.Ordinal));
        Assert.True(log.Lines.Count(l => l.Contains("wasn't accepted", StringComparison.Ordinal)) > 10);
    }

    [Theory]
    [InlineData(54, 1)]
    [InlineData(56, 2)]   // timers aren't exact, so a little early is fine
    public async Task Retry_may_be_a_few_seconds_early(int secondsLater, int calls)
    {
        var u = Create();
        u.Enqueue(At(T));
        _api.Respond = _ => BatchResult.Failed(BatchOutcome.ConnectionError, "down");
        await u.TickAsync(T.AddMinutes(1), default);
        await u.TickAsync(T.AddMinutes(1).AddSeconds(secondsLater), default);
        Assert.Equal(calls, _api.Calls.Count);
    }

    [Fact]
    public async Task Refused_api_key_after_an_outage_is_still_an_error()
    {
        var log = new ListLogger();
        var u = Create(log);
        u.Enqueue(At(T));
        _api.Respond = _ => BatchResult.Failed(BatchOutcome.ConnectionError, "no network yet");
        await u.TickAsync(T.AddMinutes(1), default);
        _api.Respond = _ => BatchResult.Failed(BatchOutcome.Unauthorized, "Invalid API Key");
        await Tick(u, T.AddMinutes(2), 30);

        Assert.Single(log.Lines, l => l.StartsWith("Error PVOutput refused the API key", StringComparison.Ordinal));
        Assert.Single(log.Lines, l => l.StartsWith("Warning", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Retry_is_not_put_off_when_daylight_saving_ends()
    {
        var u = Create();
        u.Enqueue(At(T));
        _api.Respond = _ => BatchResult.Failed(BatchOutcome.RateLimited, "Exceeded");
        await u.TickAsync(T.AddHours(5), default);           // would retry 5 minutes later
        _api.Respond = FakeApi.AcceptAll;
        await u.TickAsync(T.AddHours(4).AddMinutes(1), default);   // the clock went back an hour
        Assert.Equal(0, u.PendingCount);
    }

    [Fact]
    public async Task Log_says_when_it_will_try_again_and_warns_once()
    {
        var log = new ListLogger();
        var u = Create(log);
        u.Enqueue(At(T));
        _api.Respond = _ => BatchResult.Failed(BatchOutcome.RateLimited, "Exceeded 60 requests per hour");
        await u.TickAsync(T.AddMinutes(1), default);
        await u.TickAsync(T.AddMinutes(6), default);
        _api.Respond = FakeApi.AcceptAll;
        await u.TickAsync(T.AddMinutes(11), default);

        var retries = log.Lines.Where(l => l.Contains("Trying again at", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, retries.Count);
        Assert.StartsWith("Warning", retries[0]);
        Assert.EndsWith("Trying again at 2026-12-03 10:11", retries[0]);
        Assert.StartsWith("Information", retries[1]);
        Assert.Contains(log.Lines, l => l.Contains("answering again after 2 failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Status_missing_from_response_is_retried_others_completed()
    {
        var u = Create();
        u.Enqueue(At(T));
        u.Enqueue(At(T.AddMinutes(5)));
        _api.Respond = e => new BatchResult(BatchOutcome.Success, PvOutputClient.ParseResponse(e[0][..14] + ",1"));
        await u.TickAsync(T.AddMinutes(6), default);
        Assert.Equal(1, u.PendingCount);
    }

    [Fact]
    public async Task Not_added_response_zero_is_final()
    {
        var u = Create();
        u.Enqueue(At(T));
        _api.Respond = e => new BatchResult(BatchOutcome.Success, PvOutputClient.ParseResponse(e[0][..14] + ",0"));
        await u.TickAsync(T.AddMinutes(1), default);
        Assert.Equal(0, u.PendingCount);
    }

    [Fact]
    public async Task Batches_respect_batch_size()
    {
        _o.BatchSize = 3;
        var u = Create();
        for (var i = 0; i < 7; i++) u.Enqueue(At(T.AddMinutes(5 * i)));
        await u.TickAsync(T.AddHours(1), default);
        await u.TickAsync(T.AddHours(1).AddMinutes(1), default);
        await u.TickAsync(T.AddHours(1).AddMinutes(2), default);
        Assert.Equal([3, 3, 1], _api.Calls.Select(c => c.Count));
    }

    [Fact]
    public async Task Later_reading_in_same_slot_replaces_unsent_one()
    {
        var u = Create();
        u.Enqueue(At(T, 100));
        u.Enqueue(At(T.AddSeconds(30), 200));
        await u.TickAsync(T.AddMinutes(1), default);
        Assert.Contains(",200,", _api.Calls.Single().Single());
    }

    [Fact]
    public async Task Dry_run_sends_nothing_and_records_nothing()
    {
        _o.DryRun = true;
        var u = Create();
        u.Enqueue(At(T));
        await u.TickAsync(T.AddMinutes(1), default);
        Assert.Empty(_api.Calls);
        Assert.Equal(0, u.PendingCount);
        Assert.False(_sent.Contains(new DateTime(2026, 12, 3, 10, 5, 0)));
    }

    [Fact]
    public async Task Statuses_older_than_history_limit_are_dropped()
    {
        _o.MaxHistoryDays = 14;
        var u = Create();
        u.Enqueue(At(T));
        await u.TickAsync(T.AddDays(15), default);
        Assert.Empty(_api.Calls);
        Assert.Equal(0, u.PendingCount);
    }
}

public class PvOutputClientTests
{
    private sealed class Handler(HttpStatusCode code, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Last;
        public string? LastBody;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Last = r;
            LastBody = r.Content is null ? null : await r.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(code) { Content = new StringContent(body) };
        }
    }

    private static (PvOutputClient, Handler) Client(HttpStatusCode code, string body)
    {
        var h = new Handler(code, body);
        return (new PvOutputClient(new HttpClient(h), new PvOutputOptions { ApiKey = "secret", SystemId = 12345 }), h);
    }

    [Fact]
    public async Task Posts_batch_over_https_with_key_in_headers_not_url()
    {
        var (c, h) = Client(HttpStatusCode.OK, "20261203,10:05,1;20261203,10:10,0");
        var r = await c.AddBatchStatusAsync(["20261203,10:05,a", "20261203,10:10,b"], default);

        Assert.Equal(BatchOutcome.Success, r.Outcome);
        Assert.True(r.Accepted[new DateTime(2026, 12, 3, 10, 5, 0)]);
        Assert.False(r.Accepted[new DateTime(2026, 12, 3, 10, 10, 0)]);
        Assert.Equal(HttpMethod.Post, h.Last!.Method);
        Assert.Equal("https://pvoutput.org/service/r2/addbatchstatus.jsp", h.Last.RequestUri!.ToString());
        Assert.Equal("secret", h.Last.Headers.GetValues("X-Pvoutput-Apikey").Single());
        Assert.Equal("12345", h.Last.Headers.GetValues("X-Pvoutput-SystemId").Single());
        Assert.Equal("data=20261203%2C10%3A05%2Ca%3B20261203%2C10%3A10%2Cb", h.LastBody);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "Forbidden 403: Exceeded 60 requests per hour", BatchOutcome.RateLimited)]
    [InlineData(HttpStatusCode.Unauthorized, "Unauthorized 401: Invalid API Key", BatchOutcome.Unauthorized)]
    [InlineData(HttpStatusCode.BadRequest, "Bad request 400: Date is older than 14 days", BatchOutcome.Rejected)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "down", BatchOutcome.ConnectionError)]
    [InlineData(HttpStatusCode.NotFound, "from a proxy", BatchOutcome.ConnectionError)]
    public async Task Maps_error_responses(HttpStatusCode code, string body, BatchOutcome expected)
    {
        var (c, _) = Client(code, body);
        Assert.Equal(expected, (await c.AddBatchStatusAsync(["x"], default)).Outcome);
    }

    [Fact]
    public async Task Reads_the_system_details()
    {
        var (c, h) = Client(HttpStatusCode.OK, " Test System,6930;;0\n");
        Assert.Equal("Test System,6930;;0", await c.GetSystemAsync(default));
        Assert.Equal("https://pvoutput.org/service/r2/getsystem.jsp", h.Last!.RequestUri!.ToString());
    }

    [Theory]
    [InlineData("Test System,6930,2000,21,330,Brand,1,5000,Brand,N,20.0,No,20201116,-33.123456,151.123456,5;;0", "Test System,6930")]
    [InlineData("Test System", "Test System")]
    [InlineData("", "")]
    public void Location_is_left_out_of_what_is_logged(string reply, string logged) => Assert.Equal(logged, PvOutputClient.NameAndSize(reply));

    [Fact]
    public async Task System_details_error_says_what_PVOutput_answered()
    {
        var (c, _) = Client(HttpStatusCode.Unauthorized, "Unauthorized 401: Invalid API Key");
        var e = await Assert.ThrowsAsync<HttpRequestException>(() => c.GetSystemAsync(default));
        Assert.Contains("Invalid API Key", e.Message);
        Assert.Equal(HttpStatusCode.Unauthorized, e.StatusCode);
    }

    [Theory]
    [InlineData("<html>Sign in to the Wi-Fi</html>", BatchOutcome.ConnectionError)]   // not PVOutput answering
    [InlineData("", BatchOutcome.Success)]                                               // PVOutput, but nothing confirmed
    public async Task Ok_without_any_status(string body, BatchOutcome expected)
    {
        var (c, _) = Client(HttpStatusCode.OK, body);
        var r = await c.AddBatchStatusAsync(["x"], default);
        Assert.Equal(expected, r.Outcome);
        Assert.Empty(r.Accepted);
    }

    [Fact]
    public async Task Network_failure_is_a_connection_error()
    {
        var c = new PvOutputClient(new HttpClient(new ThrowingHandler()), new PvOutputOptions());
        Assert.Equal(BatchOutcome.ConnectionError, (await c.AddBatchStatusAsync(["x"], default)).Outcome);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => throw new HttpRequestException("timed out");
    }

    [Fact]
    public void Parses_response_ignoring_junk() =>
        Assert.Equal(2, PvOutputClient.ParseResponse(" 20261203,10:05,1 ; junk ;20261203,10:10,0;").Count);
}
