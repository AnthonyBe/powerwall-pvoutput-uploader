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

    private StatusUploader Create() => new(_api, _sent, new Slotting(5, 300, new TimeOnly(23, 55)),
        new StatusFormatter(Direction.In, true, true), _o, NullLogger.Instance);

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

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(23)]
    public async Task One_rejected_status_does_not_take_others_with_it(int bad)
    {
        var u = Create();
        for (var i = 0; i < 24; i++) u.Enqueue(At(T.AddMinutes(5 * i), i == bad ? 666 : 100));
        _api.Respond = e => e.Any(x => x.Contains(",666,", StringComparison.Ordinal)) ? BatchResult.Failed(BatchOutcome.Rejected, "400") : FakeApi.AcceptAll(e);
        for (var m = 0; m < 15; m++) await u.TickAsync(T.AddHours(3).AddMinutes(m), default);

        Assert.Equal(0, u.PendingCount);
        Assert.Equal(23, _sent.Count);
        Assert.False(_sent.Contains(new DateTime(2026, 12, 3, 10, 5, 0).AddMinutes(5 * bad)));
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

    [Fact]
    public async Task Search_goes_on_after_an_outage_in_the_middle()
    {
        var u = Create();
        for (var i = 0; i < 8; i++) u.Enqueue(At(T.AddMinutes(5 * i), i == 5 ? 666 : 100));
        var start = T.AddHours(2);
        for (var m = 0; m < 40; m++)
        {
            _api.Respond = e => m is > 1 and < 9 ? BatchResult.Failed(BatchOutcome.ConnectionError, "down")
                : e.Any(x => x.Contains(",666,", StringComparison.Ordinal)) ? BatchResult.Failed(BatchOutcome.Rejected, "400") : FakeApi.AcceptAll(e);
            await u.TickAsync(start.AddMinutes(m), default);
        }
        Assert.Equal(0, u.PendingCount);
        Assert.Equal(7, _sent.Count);
    }

    [Fact]
    public async Task Reply_that_confirms_nothing_is_an_outage()
    {
        var u = await Run(120, (now, e) => now < T.AddHours(1) ? new BatchResult(BatchOutcome.Success, PvOutputClient.ParseResponse("<html>Sign in</html>")) : FakeApi.AcceptAll(e));
        Assert.Equal(0, u.PendingCount);
        Assert.Equal(24, _sent.Count);
    }

    [Fact]
    public async Task Status_left_out_of_every_reply_is_given_up()
    {
        var leftOut = "20261203,10:05";
        var u = await Run(60, (_, e) => new BatchResult(BatchOutcome.Success, PvOutputClient.ParseResponse(string.Join(';', e.Where(x => !x.StartsWith(leftOut, StringComparison.Ordinal)).Select(x => x[..14] + ",1")))));
        Assert.Equal(0, u.PendingCount);
        Assert.Equal(11, _sent.Count);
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
        var u = new StatusUploader(_api, _sent, new Slotting(5, 300, new TimeOnly(23, 55)), new StatusFormatter(Direction.In, true, true), _o, log);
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
    public async Task Sent_status_is_not_sent_again_when_it_cannot_be_recorded()
    {
        var log = new ListLogger();
        var folder = Path.Combine(_dir.Path, "status.log");
        Directory.CreateDirectory(folder);   // a folder where the file should be, so writing fails
        var u = new StatusUploader(_api, _sent, new Slotting(5, 300, new TimeOnly(23, 55)), new StatusFormatter(Direction.In, true, true), _o, log);
        u.Enqueue(At(T));
        u.Enqueue(At(T.AddMinutes(5)));
        await u.TickAsync(T.AddMinutes(6), default);
        await u.TickAsync(T.AddMinutes(7), default);

        Assert.Single(_api.Calls);
        Assert.Equal(2, log.Lines.Count(l => l.StartsWith("Error Couldn't record", StringComparison.Ordinal)));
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
