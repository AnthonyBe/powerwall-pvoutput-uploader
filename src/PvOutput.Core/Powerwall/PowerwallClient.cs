using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using PvOutput.Core.Config;

namespace PvOutput.Core.Powerwall;

public interface IPowerwallSource
{
    /// <summary>Returns (aggregates JSON, soe JSON or null). Throws on failure.</summary>
    Task<(string Aggregates, string? Soe)> FetchAsync(CancellationToken ct);
}

/// <summary>
/// Talks to the Tesla Backup Gateway local API (firmware 20.49+ needs a login).
/// Login body matches the Java build: {"username":"customer","password":"…","email":"…","force_sm_off":false};
/// success = an AuthCookie cookie. A 401/403 on a read drops the session and logs in again next poll.
/// </summary>
public sealed class PowerwallClient : IPowerwallSource, IDisposable
{
    private readonly PowerwallOptions _o;
    private readonly ILogger _log;
    private readonly HttpClient _http;
    private readonly CookieContainer _cookies = new();
    private bool _authenticated;

    public PowerwallClient(PowerwallOptions options, ILogger logger, HttpMessageHandler? handler = null)
    {
        _o = options;
        _log = logger;
        _http = new HttpClient(handler ?? CreateHandler(options, _cookies)) { Timeout = TimeSpan.FromSeconds(15) };
    }

    private SocketsHttpHandler CreateHandler(PowerwallOptions o, CookieContainer cookies) => new SocketsHttpHandler
    {
        CookieContainer = cookies,
        UseCookies = true,
        AllowAutoRedirect = false,   // the login holds the password, which only goes to the address in the settings
        ConnectTimeout = TimeSpan.FromSeconds(15),
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, cert, _, errors) =>
            {
                var ok = ValidateCertificate(o, cert, errors);
                if (!ok) _rejectedThumbprint = (cert as X509Certificate2)?.Thumbprint ?? cert?.GetCertHashString();
                return ok;
            },
        },
    };

    private string? _rejectedThumbprint;

    /// <summary>
    /// The gateway's certificate is self-signed and issued to an IP, so normal validation always fails.
    /// Trust order: a pinned thumbprint (exact match only) → the explicit AllowSelfSignedCertificate opt-in → normal validation.
    /// </summary>
    internal static bool ValidateCertificate(PowerwallOptions o, X509Certificate? cert, SslPolicyErrors errors)
    {
        if (!string.IsNullOrWhiteSpace(o.CertificateThumbprint))
            return cert is not null && ServiceOptions.NormalizeThumbprint(cert.GetCertHashString()) == ServiceOptions.NormalizeThumbprint(o.CertificateThumbprint);
        if (errors == SslPolicyErrors.None) return true;
        return o.AllowSelfSignedCertificate;
    }

    /// <summary>Connects to the gateway and returns its certificate's SHA-1 thumbprint and subject, without trusting it.</summary>
    public static async Task<(string Thumbprint, string Subject, DateTime NotAfter)> ReadGatewayCertificateAsync(string url, CancellationToken ct)
    {
        var uri = new Uri(url);
        using var tcp = new System.Net.Sockets.TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await tcp.ConnectAsync(uri.Host, uri.Port, timeout.Token);
        X509Certificate2? seen = null;
        // Accepting any certificate is the point here: it's only read, and nothing is sent.
#pragma warning disable CA5359
        await using var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) => { seen = cert is null ? null : new X509Certificate2(cert); return true; });
#pragma warning restore CA5359
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = uri.Host }, timeout.Token);
        if (seen is null) throw new InvalidOperationException("The gateway did not present a certificate.");
        return (seen.Thumbprint, seen.Subject, seen.NotAfter);
    }

    public async Task<(string Aggregates, string? Soe)> FetchAsync(CancellationToken ct)
    {
        await LoginAsync(ct);
        var aggregates = await GetAsync(_o.Url, ct);
        string? soe = null;
        if (!string.IsNullOrWhiteSpace(_o.SocUrl) && !string.IsNullOrWhiteSpace(_o.SocParameter))
        {
            // State of charge is optional: a failure or timeout must not discard the aggregates already read.
            try { soe = await GetAsync(_o.SocUrl, ct); }
            catch (HttpRequestException e) { _log.LogWarning("State of charge read failed: {Message}", e.Message); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { _log.LogWarning("State of charge read timed out"); }
        }
        return (aggregates, soe);
    }

    private async Task LoginAsync(CancellationToken ct)
    {
        if (_authenticated) return;
        if (string.IsNullOrWhiteSpace(_o.LoginUrl))
        {
            _log.LogInformation("Skipped gateway authentication, no Powerwall.LoginUrl configured");
            _authenticated = true;
            return;
        }

        var body = new Dictionary<string, object?>
        {
            ["username"] = string.IsNullOrEmpty(_o.LoginUser) ? "customer" : _o.LoginUser,
            ["password"] = _o.LoginPassword ?? "",
        };
        if (!string.IsNullOrEmpty(_o.LoginEmail)) body["email"] = _o.LoginEmail;
        body["force_sm_off"] = false;

        // Buffered StringContent (sends Content-Length) rather than PostAsJsonAsync, which streams chunked.
        using var content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
        using var resp = await SendCheckingCertificateAsync(() => _http.PostAsync(_o.LoginUrl, content, ct));
        ThrowIfRedirected(resp, "Powerwall.LoginUrl");
        var loginUri = new Uri(_o.LoginUrl);
        var gotCookie = _cookies.GetCookies(loginUri)["AuthCookie"] is not null
            || (resp.Headers.TryGetValues("Set-Cookie", out var sc) && sc.Any(c => c.StartsWith("AuthCookie=", StringComparison.Ordinal)));
        if (resp.IsSuccessStatusCode && gotCookie)
        {
            _log.LogInformation("Successful gateway authentication");
            _authenticated = true;
        }
        else
        {
            // Unlike Java (which carried on unauthenticated), fail the poll so the reason is obvious in the log.
            throw new HttpRequestException($"Failed gateway authentication ({(int)resp.StatusCode}). Check Powerwall.LoginPassword.", null, resp.StatusCode);
        }
    }

    private async Task<string> GetAsync(string url, CancellationToken ct)
    {
        _log.LogDebug(">>> {Url}", url);
        using var resp = await SendCheckingCertificateAsync(() => _http.GetAsync(url, ct));
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _authenticated = false; // session expired: log in again next poll
            throw new HttpRequestException($"Gateway returned {(int)resp.StatusCode}: the session has expired, so the next poll logs in again", null, resp.StatusCode);
        }
        ThrowIfRedirected(resp, url == _o.SocUrl ? "Powerwall.SocUrl" : "Powerwall.Url");
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Gateway returned {(int)resp.StatusCode} for {url}", null, resp.StatusCode);
        return body;
    }

    /// <summary>Redirects aren't followed, so say which setting needs the address that this one leads to.</summary>
    private static void ThrowIfRedirected(HttpResponseMessage resp, string setting)
    {
        if ((int)resp.StatusCode is >= 300 and < 400)
            throw new HttpRequestException($"The gateway redirects to {resp.Headers.Location?.ToString() ?? "another address"} ({(int)resp.StatusCode}), which isn't followed. If that's really your gateway, put that address in {setting}.", null, resp.StatusCode);
    }

    /// <summary>Turns a rejected certificate into an actionable message instead of a bare TLS error.</summary>
    private async Task<HttpResponseMessage> SendCheckingCertificateAsync(Func<Task<HttpResponseMessage>> send)
    {
        _rejectedThumbprint = null;
        try { return await send(); }
        catch (HttpRequestException e) when (_rejectedThumbprint is not null)
        {
            var hint = string.IsNullOrWhiteSpace(_o.CertificateThumbprint)
                ? "The gateway's certificate is self-signed and not trusted. Run 'PowerwallUploader.exe pin-cert' and put the thumbprint in Powerwall.CertificateThumbprint."
                : $"The gateway's certificate ({_rejectedThumbprint}) does not match Powerwall.CertificateThumbprint. If the gateway was reset or updated, run 'PowerwallUploader.exe pin-cert' again.";
            throw new HttpRequestException(hint, e);
        }
    }

    public void Dispose() => _http.Dispose();
}
