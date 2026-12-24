using System.Net;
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

    [Fact]
    public async Task Gives_up_after_hard_retry_limit_and_throttles_after_soft_limit()
    {
        var u = Create();
        u.Enqueue(At(T));
        _api.Respond = _ => BatchResult.Failed(BatchOutcome.Rejected, "400 Bad request");
        for (var i = 1; i <= 30 && u.PendingCount > 0; i++)
            await u.TickAsync(T.AddMinutes(i), default);

        Assert.Equal(0, u.PendingCount);
        Assert.Equal(4, _api.Calls.Count);          // MaxRetriesHard
        Assert.False(_sent.Contains(new DateTime(2026, 12, 3, 10, 5, 0)));
    }

    [Fact]
    public async Task Rate_limit_does_not_count_towards_retry_limit()
    {
        var u = Create();
        u.Enqueue(At(T));
        _api.Respond = _ => BatchResult.Failed(BatchOutcome.RateLimited, "Forbidden 403: Exceeded 60 requests per hour");
        for (var i = 1; i <= 10; i++) await u.TickAsync(T.AddMinutes(i), default);
        Assert.Equal(1, u.PendingCount);
        Assert.Equal(10, _api.Calls.Count);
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
