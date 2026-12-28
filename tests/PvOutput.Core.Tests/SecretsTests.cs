using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PvOutput.Core.Config;
using PvOutput.Core.Powerwall;
using PvOutput.Core.Storage;
using PvOutput.Core.Upload;

namespace PvOutput.Core.Tests;

public class SecretFileTests
{
    [Fact]
    public void Writes_the_text_without_a_byte_order_mark()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "pvoutput.json");
        SecretFile.CreateNew(path, "{ \"é\": 1 }");
        Assert.Equal("{ \"é\": 1 }"u8.ToArray(), File.ReadAllBytes(path));
    }

    [Fact]
    public void Nobody_else_can_read_it()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "pvoutput.json");
        SecretFile.CreateNew(path, "secret");
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            return;
        }
        var security = new FileInfo(path).GetAccessControl();
        var allowed = new HashSet<string>();
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier))) allowed.Add(rule.IdentityReference.Value);
        string[] expected = Environment.IsPrivilegedProcess ? ["S-1-5-18", "S-1-5-32-544"] : ["S-1-5-18", "S-1-5-32-544", WindowsIdentity.GetCurrent().User!.Value];
        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(expected.ToHashSet(), allowed);
    }

    [Fact]
    public void Never_overwrites_a_file()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "pvoutput.json");
        File.WriteAllText(path, "mine");
        Assert.Throws<IOException>(() => SecretFile.CreateNew(path, "new"));
        Assert.Equal("mine", File.ReadAllText(path));
    }
}

/// <summary>A server on this computer that answers every request with a redirect to itself, and counts the requests.</summary>
public sealed class RedirectTests : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serving;
    private int _requests;

    public RedirectTests()
    {
        _listener.Start();
        _serving = ServeAsync();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _serving.Wait(TimeSpan.FromSeconds(10));
        _stop.Dispose();
    }

    private string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var stream = client.GetStream();
                if (await stream.ReadAsync(new byte[4096], _stop.Token) == 0) continue;
                Interlocked.Increment(ref _requests);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 307 Temporary Redirect\r\nLocation: {Url}/elsewhere\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), _stop.Token);
            }
            catch (IOException) { }
            catch (Exception e) when (e is OperationCanceledException or SocketException or InvalidOperationException) { return; }
        }
    }

    [Fact]
    public async Task The_api_key_is_not_sent_on_and_the_upload_is_tried_again()
    {
        using var http = PvOutputClient.CreateHttpClient();
        var client = new PvOutputClient(http, new PvOutputOptions { ApiKey = "k", SystemId = 1, ServiceUrl = Url });

        var result = await client.AddBatchStatusAsync(["20261203,10:05,-1,-1,-1.0,100"], default);

        Assert.Equal(BatchOutcome.ConnectionError, result.Outcome);   // which keeps the status queued
        Assert.Contains("/elsewhere, which isn't followed. Check PvOutput.ServiceUrl", result.Message, StringComparison.Ordinal);
        Assert.Equal(1, _requests);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetSystemAsync(default));
        Assert.Equal(2, _requests);
    }

    [Fact]
    public async Task The_gateway_password_is_not_sent_on()
    {
        using var c = new PowerwallClient(new PowerwallOptions { Url = Url, LoginUrl = Url + "/login", LoginPassword = "p" }, NullLogger.Instance);
        var e = await Assert.ThrowsAsync<HttpRequestException>(() => c.FetchAsync(default));
        Assert.Contains("/elsewhere (307)", e.Message, StringComparison.Ordinal);
        Assert.Contains("Powerwall.LoginUrl", e.Message, StringComparison.Ordinal);
        Assert.Equal(1, _requests);
    }

    [Fact]
    public async Task A_redirected_reading_says_which_setting_to_change()
    {
        using var c = new PowerwallClient(new PowerwallOptions { Url = Url }, NullLogger.Instance);
        var e = await Assert.ThrowsAsync<HttpRequestException>(() => c.FetchAsync(default));
        Assert.Contains("put that address in Powerwall.Url.", e.Message, StringComparison.Ordinal);
    }
}
