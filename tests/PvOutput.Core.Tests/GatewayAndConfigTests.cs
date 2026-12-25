using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PvOutput.Core.Config;
using PvOutput.Core.Powerwall;

namespace PvOutput.Core.Tests;

public class PowerwallClientTests
{
    private sealed class Gateway : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public string? LoginBody;
        public Queue<HttpStatusCode> AggregateCodes { get; } = new();
        public bool LoginSetsCookie = true;
        public bool SoeTimesOut;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            Requests.Add($"{r.Method} {path}");
            if (path == "/api/login/Basic")
            {
                LoginBody = await r.Content!.ReadAsStringAsync(ct);
                var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
                if (LoginSetsCookie) resp.Headers.Add("Set-Cookie", "AuthCookie=abc; Path=/");
                return resp;
            }
            if (path == "/api/meters/aggregates")
            {
                var code = AggregateCodes.Count > 0 ? AggregateCodes.Dequeue() : HttpStatusCode.OK;
                return new HttpResponseMessage(code) { Content = new StringContent("""{"load":{"instant_power":1}}""") };
            }
            if (SoeTimesOut) throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"percentage":50}""") };
        }
    }

    private static PowerwallOptions Options() => new()
    {
        Url = "https://gw/api/meters/aggregates", LoginUrl = "https://gw/api/login/Basic", LoginPassword = "pw\"x",
        SocUrl = "https://gw/api/system_status/soe", SocParameter = "v11",
    };

    [Fact]
    public async Task Logs_in_once_then_reads_aggregates_and_soc()
    {
        var gw = new Gateway();
        using var c = new PowerwallClient(Options(), NullLogger.Instance, gw);
        var (agg, soe) = await c.FetchAsync(default);
        await c.FetchAsync(default);

        Assert.Contains("instant_power", agg);
        Assert.Contains("percentage", soe);
        Assert.Equal(1, gw.Requests.Count(r => r.EndsWith("/api/login/Basic", StringComparison.Ordinal)));
        // Proper JSON encoding (the Java build concatenated strings, so a quote in the password broke login).
        var login = JsonElement.Parse(gw.LoginBody!);
        Assert.Equal("customer", login.GetProperty("username").GetString());
        Assert.Equal("pw\"x", login.GetProperty("password").GetString());
        Assert.False(login.GetProperty("force_sm_off").GetBoolean());
        Assert.False(login.TryGetProperty("email", out _));
    }

    [Fact]
    public async Task State_of_charge_timeout_keeps_the_aggregates()
    {
        using var c = new PowerwallClient(Options(), NullLogger.Instance, new Gateway { SoeTimesOut = true });
        var (agg, soe) = await c.FetchAsync(default);
        Assert.Contains("instant_power", agg);
        Assert.Null(soe);
    }

    [Fact]
    public async Task Shutdown_during_state_of_charge_read_is_not_swallowed()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var c = new PowerwallClient(Options(), NullLogger.Instance, new Gateway { SoeTimesOut = true });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.FetchAsync(cts.Token));
    }

    [Fact]
    public async Task Expired_session_logs_in_again_on_next_poll()
    {
        var gw = new Gateway();
        gw.AggregateCodes.Enqueue(HttpStatusCode.OK);
        gw.AggregateCodes.Enqueue(HttpStatusCode.Unauthorized);
        using var c = new PowerwallClient(Options(), NullLogger.Instance, gw);

        await c.FetchAsync(default);
        await Assert.ThrowsAsync<HttpRequestException>(() => c.FetchAsync(default));
        await c.FetchAsync(default);

        Assert.Equal(2, gw.Requests.Count(r => r.EndsWith("/api/login/Basic", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Failed_login_throws_with_hint()
    {
        using var c = new PowerwallClient(Options(), NullLogger.Instance, new Gateway { LoginSetsCookie = false });
        var e = await Assert.ThrowsAsync<HttpRequestException>(() => c.FetchAsync(default));
        Assert.Contains("LoginPassword", e.Message);
    }

    [Fact]
    public async Task No_login_url_skips_authentication()
    {
        var gw = new Gateway();
        var o = Options();
        o.LoginUrl = null;
        o.SocUrl = null;
        using var c = new PowerwallClient(o, NullLogger.Instance, gw);
        var (_, soe) = await c.FetchAsync(default);
        Assert.Null(soe);
        Assert.Equal(["GET /api/meters/aggregates"], gw.Requests);
    }

    private static X509Certificate2 SelfSigned(string cn)
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var req = new CertificateRequest($"CN={cn}", key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    [Fact]
    public void Default_does_not_trust_a_self_signed_gateway()
    {
        using var cert = SelfSigned("gateway");
        Assert.False(PowerwallClient.ValidateCertificate(new PowerwallOptions(), cert, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void Pinned_thumbprint_trusts_only_that_certificate()
    {
        using var gateway = SelfSigned("gateway");
        using var impostor = SelfSigned("gateway");
        var o = new PowerwallOptions { CertificateThumbprint = string.Join(':', gateway.Thumbprint.Chunk(2).Select(c => new string(c))).ToLowerInvariant() };

        Assert.True(PowerwallClient.ValidateCertificate(o, gateway, SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(PowerwallClient.ValidateCertificate(o, impostor, SslPolicyErrors.RemoteCertificateChainErrors));
        // A pin is exact: even a publicly valid certificate that isn't the pinned one is refused.
        Assert.False(PowerwallClient.ValidateCertificate(o, impostor, SslPolicyErrors.None));
    }

    [Theory]
    [InlineData(true, null, SslPolicyErrors.RemoteCertificateNameMismatch, true)]
    [InlineData(false, null, SslPolicyErrors.RemoteCertificateChainErrors, false)]
    [InlineData(false, null, SslPolicyErrors.None, true)]
    [InlineData(true, "AB:CD", SslPolicyErrors.RemoteCertificateChainErrors, false)] // pinned, cert doesn't match
    public void Certificate_policy(bool allowSelfSigned, string? thumb, SslPolicyErrors errors, bool ok) =>
        Assert.Equal(ok, PowerwallClient.ValidateCertificate(new PowerwallOptions { AllowSelfSignedCertificate = allowSelfSigned, CertificateThumbprint = thumb }, null, errors));
}

public class ConfigTests
{
    [Fact]
    public void Imports_java_ini_files()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "pvoutput.ini"), """
            # comment
            key=abc123
            sid=12345
            dir=D:/Applications/PVOutput
            format=powerwall
            endtime=23:55
            direction=in
            service-dryrun=false
            service-url=http://pvoutput.org
            max-retries-soft=30
            max-retries-hard=40
            upload-temperature=true
            upload-voltage=true
            """);
        File.WriteAllText(Path.Combine(dir.Path, "powerwall.ini"), """
            #url=https://192.168.91.1/api/meters/aggregates
            url=https://192.168.91.1/api/meters/aggregates
            login-url=https://192.168.91.1/api/login/Basic
            login-pass=secret
            poll=300
            direction=in
            # power=instant_power
            voltage=instant_average_voltage
            soc-url=https://192.168.91.1/api/system_status/soe
            soc-parameter=v11
            v7=battery.instant_power
            v8=load.instant_power
            v9=solar.energy_exported
            v10=site.instant_power
            v12=solar.instant_power
            # rule=
            """);

        var notes = new List<string>();
        var o = IniImporter.Import(dir.Path, notes);

        Assert.Equal("abc123", o.PvOutput.ApiKey);
        Assert.Equal(12345, o.PvOutput.SystemId);
        Assert.Equal(@"D:\Applications\PVOutput", o.LogDirectory);
        Assert.Equal("https://pvoutput.org", o.PvOutput.ServiceUrl);
        Assert.Contains(notes, n => n.Contains("upgraded"));
        Assert.Equal("https://192.168.91.1/api/meters/aggregates", o.Powerwall.Url);
        Assert.Equal("secret", o.Powerwall.LoginPassword);
        Assert.Equal("customer", o.Powerwall.LoginUser);
        Assert.Equal("instant_power", o.Powerwall.PowerField);
        Assert.Equal("v11", o.Powerwall.SocParameter);
        Assert.Equal(5, o.Powerwall.Extended.Count);
        Assert.Equal("battery.instant_power", o.Powerwall.Extended["v7"]);
        Assert.Empty(o.Validate());
    }

    [Fact]
    public void Properties_reader_follows_java_escaping_rules()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "x.ini");
        File.WriteAllText(path, string.Join("\n",
            @"login-pass=pw\\x",                 // escaped backslash -> pw\x
            @"unicode=caf\u00e9",                // \uXXXX
            @"tabbed=a\tb",
            @"key\=with\:seps=v",                // escaped separators inside the key
            @"spaced   =   value with spaces  ",  // separator whitespace skipped, trailing kept (Java)
            @"colon:value",
            @"bare value",                        // whitespace separates key and value
            @"multi=one,\",                      // continuation line
            @"      two",
            @"! bang comment",
            @"# hash comment \",                 // comments never continue
            @"after=comment"));

        var d = IniImporter.ReadProperties(path);

        Assert.Equal(@"pw\x", d["login-pass"]);
        Assert.Equal("café", d["unicode"]);
        Assert.Equal("a\tb", d["tabbed"]);
        Assert.Equal("v", d["key=with:seps"]);
        Assert.Equal("value with spaces  ", d["spaced"]);
        Assert.Equal("value", d["colon"]);
        Assert.Equal("value", d["bare"]);
        Assert.Equal("one,two", d["multi"]);
        Assert.Equal("comment", d["after"]);
        Assert.Equal(9, d.Count);
    }

    [Fact]
    public void Imported_password_keeps_java_value_other_fields_are_trimmed()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "pvoutput.ini"), "key=k \nsid=12345 ");
        File.WriteAllText(Path.Combine(dir.Path, "powerwall.ini"), "url=https://gw/api/meters/aggregates \nlogin-pass=a\\\\b \npoll=60 ");
        var o = IniImporter.Import(dir.Path, []);
        Assert.Equal(@"a\b ", o.Powerwall.LoginPassword);
        Assert.Equal("https://gw/api/meters/aggregates", o.Powerwall.Url);
        Assert.Equal(60, o.Powerwall.PollSeconds);
        Assert.Equal("k", o.PvOutput.ApiKey);
    }

    [Fact]
    public void Non_powerwall_format_and_rules_produce_notes()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "pvoutput.ini"), "format=aurora\nkey=k\nsid=1");
        File.WriteAllText(Path.Combine(dir.Path, "powerwall.ini"), "url=https://gw/api/meters/aggregates\nrule=v5 = v5 / 3;");
        var notes = new List<string>();
        IniImporter.Import(dir.Path, notes);
        Assert.Contains(notes, n => n.Contains("aurora"));
        Assert.Contains(notes, n => n.Contains("rule"));
        Assert.Contains(notes, n => n.Contains("no dir"));
    }

    [Fact]
    public void Validation_reports_every_problem()
    {
        var o = new ServiceOptions
        {
            PvOutput = { ApiKey = "", SystemId = 0, StatusIntervalMinutes = 7, EndTime = "25:99", BatchSize = 0 },
            Powerwall = { Url = "not a url", PollSeconds = 1, SocParameter = "v13", Extended = { ["v6"] = "battery" } },
            TimeZone = "Mars/Olympus",
        };
        var errors = o.Validate().ToList();
        Assert.Equal(11, errors.Count);
    }

    [Theory]
    [InlineData("23:55", true)]
    [InlineData("23.55", false)]   // how Danish writes it: the service reads every time the same way, whatever the language
    public void End_time_is_read_the_same_way_in_every_language(string endTime, bool ok)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("da-DK");
        try
        {
            var o = Valid();
            o.PvOutput.EndTime = endTime;
            Assert.Equal(ok, !o.Validate().Any());
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Dry_run_does_not_need_credentials()
    {
        var o = new ServiceOptions { PvOutput = { DryRun = true } };
        Assert.Empty(o.Validate());
    }

    private static readonly JsonSerializerOptions SampleJson =
        new() { PropertyNameCaseInsensitive = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    [Fact]
    public void Sample_config_binds_and_validates()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "pvoutput.sample.json");
        var o = JsonSerializer.Deserialize<ServiceOptions>(File.ReadAllText(path),
            SampleJson)!;
        // The only problem with the sample is the placeholder thumbprint: you can't install it without pinning.
        Assert.Contains("pin-cert", Assert.Single(o.Validate()));
        Assert.Equal(5, o.Powerwall.Extended.Count);
        Assert.False(o.Powerwall.AllowSelfSignedCertificate);
    }

    [Theory]
    [InlineData("https://pvoutput.org", true)]
    [InlineData("http://pvoutput.org", false)]       // API key would travel in cleartext
    [InlineData("http://127.0.0.1:18080", true)]     // loopback test rigs only
    [InlineData("http://localhost:18080", true)]
    [InlineData("ftp://pvoutput.org", false)]
    [InlineData("pvoutput.org", false)]
    public void Only_https_or_loopback_urls_are_secure(string url, bool ok) => Assert.Equal(ok, ServiceOptions.IsSecureUrl(url));

    [Fact]
    public void Plain_http_endpoints_are_rejected()
    {
        var o = Valid();
        o.PvOutput.ServiceUrl = "http://pvoutput.org";
        o.Powerwall.Url = "http://192.168.91.1/api/meters/aggregates";
        o.Powerwall.LoginUrl = "http://192.168.91.1/api/login/Basic";
        o.Powerwall.SocUrl = "http://192.168.91.1/api/system_status/soe";
        var errors = o.Validate().ToList();
        Assert.Equal(4, errors.Count);
        Assert.All(errors, e => Assert.Contains("https://", e));
    }

    [Fact]
    public void Login_url_is_optional_but_must_be_https_when_set()
    {
        var o = Valid();
        o.Powerwall.LoginUrl = null;
        Assert.Empty(o.Validate());
    }

    [Theory]
    [InlineData("logs", false)]
    [InlineData(@"\logs", false)]
    [InlineData("D:logs", false)]
    [InlineData(@"D:\logs", true)]
    [InlineData(@"\\server\share\logs", true)]
    public void LogDirectory_must_be_a_full_path(string directory, bool ok)
    {
        var o = Valid();
        o.LogDirectory = directory;
        Assert.Equal(ok || !OperatingSystem.IsWindows(), !o.Validate().Any());   // only checked on Windows
    }

    [Theory]
    [InlineData("A1B2C3D4E5F60718293A4B5C6D7E8F9012345678", true)]
    [InlineData("a1:b2:c3:d4:e5:f6:07:18:29:3a:4b:5c:6d:7e:8f:90:12:34:56:78", true)] // as copied from a browser
    [InlineData("A1B2C3", false)]
    public void Thumbprint_must_be_sha1(string thumb, bool ok)
    {
        var o = Valid();
        o.Powerwall.CertificateThumbprint = thumb;
        Assert.Equal(ok, !o.Validate().Any());
    }

    private static ServiceOptions Valid() => new()
    {
        PvOutput = { ApiKey = "k", SystemId = 1 },
        Powerwall = { Url = "https://192.168.91.1/api/meters/aggregates", LoginUrl = "https://192.168.91.1/api/login/Basic" },
    };

    [Theory]
    [InlineData("v7", 7)]
    [InlineData("V12", 12)]
    [InlineData("v6", null)]
    [InlineData("v13", null)]
    [InlineData("x", null)]
    [InlineData(null, null)]
    public void Extended_slot_parsing(string? s, int? expected) => Assert.Equal(expected, ExtendedSlot.Parse(s));
}
