using System.Globalization;
using System.Net;
using PvOutput.Core.Config;

namespace PvOutput.Core.Upload;

public enum BatchOutcome { Success, ConnectionError, Unauthorized, RateLimited, Rejected }

public sealed record BatchResult(BatchOutcome Outcome, IReadOnlyDictionary<DateTime, bool> Accepted, string? Message = null)
{
    public static BatchResult Failed(BatchOutcome o, string message) => new(o, new Dictionary<DateTime, bool>(), message);
}

public interface IPvOutputApi
{
    Task<BatchResult> AddBatchStatusAsync(IReadOnlyList<string> entries, CancellationToken ct);
    Task<string> GetSystemAsync(CancellationToken ct);
}

/// <summary>
/// PVOutput r2 API client. Differences from the Java build: HTTPS by default, and the API key goes
/// in headers on a POST instead of in a logged GET query string.
/// </summary>
public sealed class PvOutputClient(HttpClient http, PvOutputOptions options) : IPvOutputApi
{
    /// <summary>
    /// A client that doesn't follow redirects: .NET would send the API key's header on to wherever they lead. A redirect
    /// counts as a connection problem, so nothing is lost.
    /// </summary>
    public static HttpClient CreateHttpClient() =>
        new(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(15) }) { Timeout = TimeSpan.FromSeconds(30) };

    private Uri Endpoint(string page) => new(new Uri(options.ServiceUrl.TrimEnd('/') + "/"), "service/r2/" + page);

    private HttpRequestMessage Request(HttpMethod method, string page, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(method, Endpoint(page)) { Content = content };
        req.Headers.Add("X-Pvoutput-Apikey", options.ApiKey);
        req.Headers.Add("X-Pvoutput-SystemId", options.SystemId.ToString(CultureInfo.InvariantCulture));
        return req;
    }

    /// <summary>
    /// The system's name and size from getsystem.jsp's reply. The rest isn't for logs, which people post when they ask
    /// for help: the reply goes on with the postcode, and the location of the panels.
    /// </summary>
    public static string NameAndSize(string system) => string.Join(',', system.Split(';')[0].Split(',').Take(2));

    public async Task<string> GetSystemAsync(CancellationToken ct)
    {
        using var resp = await http.SendAsync(Request(HttpMethod.Get, "getsystem.jsp"), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"getsystem.jsp {(int)resp.StatusCode}: {body.Trim()}", null, resp.StatusCode);
        return body.Trim();
    }

    public async Task<BatchResult> AddBatchStatusAsync(IReadOnlyList<string> entries, CancellationToken ct)
    {
        var form = new FormUrlEncodedContent([new("data", string.Join(';', entries))]);
        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(Request(HttpMethod.Post, "addbatchstatus.jsp", form), ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return BatchResult.Failed(BatchOutcome.ConnectionError, e.Message);
        }

        using (resp)
        {
            var body = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            return resp.StatusCode switch
            {
                // Not PVOutput's kind of answer at all: the sign-in page of a public network, for example.
                HttpStatusCode.OK when body.Length > 0 && ParseResponse(body).Count == 0
                    => BatchResult.Failed(BatchOutcome.ConnectionError, "unexpected reply " + (body.Length > 100 ? body[..100] + "…" : body)),
                HttpStatusCode.OK => new BatchResult(BatchOutcome.Success, ParseResponse(body)),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when body.Contains("Exceeded", StringComparison.OrdinalIgnoreCase)
                    => BatchResult.Failed(BatchOutcome.RateLimited, body),
                HttpStatusCode.TooManyRequests => BatchResult.Failed(BatchOutcome.RateLimited, body),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => BatchResult.Failed(BatchOutcome.Unauthorized, body),
                HttpStatusCode.BadRequest => BatchResult.Failed(BatchOutcome.Rejected, body),
                >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest
                    => BatchResult.Failed(BatchOutcome.ConnectionError, $"{(int)resp.StatusCode} redirect to {resp.Headers.Location?.ToString() ?? "another address"}, which isn't followed. Check PvOutput.ServiceUrl"),
                // Anything else (a server error, or an answer from a proxy) says nothing about the statuses.
                _ => BatchResult.Failed(BatchOutcome.ConnectionError, $"{(int)resp.StatusCode} {body}"),
            };
        }
    }

    /// <summary>"20261203,10:05,1;20261203,10:10,0" — 1 = added, 0 = not added (e.g. duplicate).</summary>
    public static IReadOnlyDictionary<DateTime, bool> ParseResponse(string body)
    {
        var map = new Dictionary<DateTime, bool>();
        foreach (var item in body.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var f = item.Split(',');
            if (f.Length >= 3 && DateTime.TryParseExact(f[0] + f[1], "yyyyMMddHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var slot))
                map[slot] = f[2] == "1";
        }
        return map;
    }
}
