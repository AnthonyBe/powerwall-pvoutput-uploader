using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PvOutput.Core.Config;
using PvOutput.Core.Powerwall;

namespace PvOutput.Core.Tests;

/// <summary>Real TLS connections to a stand-in gateway on this computer, which has a self-signed certificate like the real one.</summary>
public sealed class GatewayTlsTests : IDisposable
{
    private readonly X509Certificate2 _certificate = SelfSigned();
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serving;
    private int _requests;

    public GatewayTlsTests()
    {
        _listener.Start();
        _serving = ServeAsync();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _serving.Wait(TimeSpan.FromSeconds(10));
        _certificate.Dispose();
        _stop.Dispose();
    }

    private string Url => $"https://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/api/meters/aggregates";

    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=stand-in gateway", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        // Windows can only serve TLS with a key that has been through a file format.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                await using var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
                if (await tls.ReadAsync(new byte[4096], _stop.Token) == 0) continue;
                Interlocked.Increment(ref _requests);
                const string body = """{"load":{"instant_power":1}}""";
                await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), _stop.Token);
            }
            catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException)
            {
                // The client refused the certificate, or closed the connection after looking at it.
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or InvalidOperationException)   // the last: already stopped
            {
                return;
            }
        }
    }

    [Fact]
    public async Task Reading_the_certificate_gives_the_thumbprint_to_pin()
    {
        var (thumbprint, subject, notAfter) = await PowerwallClient.ReadGatewayCertificateAsync(Url, default);

        Assert.Equal(_certificate.Thumbprint, thumbprint);
        Assert.Equal("CN=stand-in gateway", subject);
        Assert.Equal(_certificate.NotAfter, notAfter);
        Assert.Equal(0, _requests);   // nothing is asked of a gateway that isn't trusted yet
    }

    [Fact]
    public async Task Pinned_gateway_is_read()
    {
        using var c = new PowerwallClient(new PowerwallOptions { Url = Url, CertificateThumbprint = _certificate.Thumbprint }, NullLogger.Instance);
        Assert.Contains("instant_power", (await c.FetchAsync(default)).Aggregates);
    }

    [Theory]
    [InlineData(null, "is self-signed and not trusted")]
    [InlineData("A1B2C3D4E5F60718293A4B5C6D7E8F9012345678", "does not match Powerwall.CertificateThumbprint")]
    public async Task Untrusted_gateway_is_refused_and_the_message_says_how_to_fix_it(string? pinned, string expected)
    {
        using var c = new PowerwallClient(new PowerwallOptions { Url = Url, CertificateThumbprint = pinned }, NullLogger.Instance);
        var e = await Assert.ThrowsAsync<HttpRequestException>(() => c.FetchAsync(default));

        Assert.Contains(expected, e.Message);
        Assert.Contains("pin-cert", e.Message);
        Assert.Equal(0, _requests);   // refused before anything was sent
    }
}
