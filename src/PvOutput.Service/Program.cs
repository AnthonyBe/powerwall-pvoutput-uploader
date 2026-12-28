using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using PvOutput.Core.Config;
using PvOutput.Core.Powerwall;
using PvOutput.Core.Storage;
using PvOutput.Core.Updates;
using PvOutput.Core.Upload;
using PvOutput.Service;

// ---- Command line ---------------------------------------------------------------------------
//   PowerwallUploader.exe                          run (as a Windows service, or in a console for testing)
//   PowerwallUploader.exe --config <file>          use a config file other than pvoutput.json next to the exe
//   PowerwallUploader.exe import-ini <conf dir> [out.json]   convert the Java pvoutput.ini + powerwall.ini
//   PowerwallUploader.exe validate                 check the config and exit
//   PowerwallUploader.exe test                     one gateway read + PVOutput getsystem check, uploads nothing
//   PowerwallUploader.exe pin-cert                 show the gateway certificate's thumbprint for Powerwall.CertificateThumbprint
// Relative --config paths are relative to the current directory (not the exe folder, which the host uses as content root).
// An empty PVOUTPUT_CONFIG counts as not set: that's what PowerShell 7 leaves behind when someone sets it to $null.
var configPath = Path.GetFullPath(ArgValue(args, "--config")
                 ?? (Environment.GetEnvironmentVariable("PVOUTPUT_CONFIG") is { Length: > 0 } chosen ? chosen : null)
                 ?? Path.Combine(AppContext.BaseDirectory, "pvoutput.json"));
var command = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal) && a != ArgValue(args, "--config"))?.ToLowerInvariant();

if (command == "import-ini") return await ImportIniAsync(args, configPath);
if (command == "pin-cert") return await PinCertAsync(configPath);
if (!File.Exists(configPath))
{
    Console.Error.WriteLine($"Config file not found: {configPath}");
    Console.Error.WriteLine("Create it with 'PowerwallUploader.exe import-ini \"C:\\Program Files (x86)\\PVOutput\\conf\"' or copy pvoutput.sample.json.");
    return 2;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [], ContentRootPath = AppContext.BaseDirectory });
builder.Configuration.Sources.Clear();
AddSettings(builder.Configuration, configPath);

builder.Services.AddWindowsService(o => o.ServiceName = "PowerwallUploader");
builder.Services.Configure<ServiceOptions>(builder.Configuration);

var settings = builder.Configuration.Get<ServiceOptions>() ?? new ServiceOptions();
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "yyyy-MM-dd HH:mm:ss "; });
builder.Logging.AddProvider(new RollingFileLoggerProvider(Path.Combine(settings.LogDirectory, "service-logs"), keepDays: 30));
if (OperatingSystem.IsWindows())
    AddWindowsEventLog(builder.Logging);

var errors = settings.Validate().ToList();
if (errors.Count > 0)
{
    Console.Error.WriteLine($"Configuration errors in {configPath}:");
    errors.ForEach(e => Console.Error.WriteLine("  - " + e));
    return 2;
}
// Only for commands: a drive that's late when the PC starts must not stop the service, which keeps trying.
if (command is "validate" or "test")
{
    try
    {
        Directory.CreateDirectory(settings.LogDirectory);
        var probe = Path.Combine(settings.LogDirectory, $"write-test-{Guid.NewGuid():N}.tmp");
        using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"LogDirectory '{settings.LogDirectory}' can't be used: {e.Message}");
        return 2;
    }
}
if (command == "validate")
{
    Console.WriteLine($"{configPath} is valid.");
    Console.WriteLine($"LogDirectory: {settings.LogDirectory}");   // the README's rollback steps read this line
    if (builder.Configuration[nameof(ServiceOptions.LogDirectory)] is null)
        Console.WriteLine("LogDirectory isn't set, so that's the default.");   // install-service.ps1 looks for this one
    return 0;
}

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(settings.ResolveTimeZone());
builder.Services.AddSingleton<IPvOutputApi>(new PvOutputClient(
    PvOutputClient.CreateHttpClient(),
    settings.PvOutput));
builder.Services.AddSingleton<IPowerwallSource>(sp => new PowerwallClient(settings.Powerwall, sp.GetRequiredService<ILoggerFactory>().CreateLogger("Powerwall")));
builder.Services.AddSingleton(new ReadingLog(settings.LogDirectory, settings.Powerwall.LogFilePrefix));
builder.Services.AddSingleton(sp => new StatusUploader(
    sp.GetRequiredService<IPvOutputApi>(),
    new SentLog(Path.Combine(settings.LogDirectory, "status.log"), DateTime.Now.AddDays(-settings.PvOutput.MaxHistoryDays)),
    new Slotting(settings.PvOutput.StatusIntervalMinutes, settings.Powerwall.PollSeconds, TimeOnly.Parse(settings.PvOutput.EndTime, CultureInfo.InvariantCulture)),
    new StatusFormatter(settings.Powerwall.Direction, settings.PvOutput.UploadTemperature, settings.PvOutput.UploadVoltage),
    settings.PvOutput,
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Upload")));

builder.Services.AddSingleton(sp =>
{
    // Its own client: it never carries a key, and UpdateChecker decides which redirects to follow.
    var github = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15), AllowAutoRedirect = false });
    github.DefaultRequestHeaders.UserAgent.ParseAdd("PowerwallUploader");
    var version = typeof(PvOutputWorker).Assembly.GetName().Version!;
    return new UpdateChecker(github, new Version(version.Major, version.Minor, version.Build), Path.Combine(settings.LogDirectory, "update-check.json"),
        settings.CheckForUpdates, settings.ResolveTimeZone(), TimeProvider.System, sp.GetRequiredService<ILoggerFactory>().CreateLogger("Update"));
});

if (command == "test")
{
    using var host = builder.Build();
    return await SelfTest.RunAsync(host.Services);
}

builder.Services.AddHostedService<PvOutputWorker>();
builder.Services.AddHostedService<UpdateCheckWorker>();
await builder.Build().RunAsync();
return 0;

static void AddSettings(IConfigurationBuilder configuration, string configPath) => configuration
    .AddJsonFile(configPath, optional: false, reloadOnChange: false)
    // e.g. PVOUTPUT_PvOutput__DryRun. Not for secrets: every account on the PC can read the computer's variables.
    .AddEnvironmentVariables("PVOUTPUT_");

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static void AddWindowsEventLog(ILoggingBuilder logging) =>
    logging.AddEventLog(new Microsoft.Extensions.Logging.EventLog.EventLogSettings { SourceName = "PowerwallUploader" })
           .AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(l => l >= LogLevel.Warning);

static string? ArgValue(string[] a, string name) { var i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

static async Task<int> PinCertAsync(string configPath)
{
    if (!File.Exists(configPath)) { Console.Error.WriteLine($"{configPath} not found."); return 1; }
    var url = new PowerwallOptions().Url;
    try
    {
        // Read like the service does, so an environment variable that changes the address applies here too.
        var configuration = new ConfigurationBuilder();
        AddSettings(configuration, configPath);
        url = configuration.Build()["Powerwall:Url"] ?? url;
        var (thumb, subject, notAfter) = await PowerwallClient.ReadGatewayCertificateAsync(url, CancellationToken.None);
        Console.WriteLine($"Gateway {new Uri(url).Host} presents: {subject} (expires {notAfter:yyyy-MM-dd})");
        Console.WriteLine("Check this is your gateway, then set in pvoutput.json:");
        Console.WriteLine($"  \"CertificateThumbprint\": \"{thumb}\"");
        return 0;
    }
    catch (Exception e) { Console.Error.WriteLine($"Could not read the certificate from {url}: {e.Message}"); return 1; }
}

static async Task<int> ImportIniAsync(string[] args, string defaultOut)
{
    var rest = args.SkipWhile(a => !a.Equals("import-ini", StringComparison.OrdinalIgnoreCase)).Skip(1).ToArray();
    if (rest.Length == 0) { Console.Error.WriteLine("Usage: PowerwallUploader.exe import-ini \"C:\\Program Files (x86)\\PVOutput\\conf\" [pvoutput.json]"); return 1; }
    var outPath = rest.Length > 1 ? rest[1] : defaultOut;
    if (File.Exists(outPath)) { Console.Error.WriteLine($"{outPath} already exists; delete it or pass another output path."); return 1; }

    var notes = new List<string>();
    var options = IniImporter.Import(rest[0], notes);

    // Pin the gateway's self-signed certificate now, while we're on the LAN with it, so the service
    // trusts exactly this gateway instead of any certificate (the Java build trusted any).
    try
    {
        var (thumb, subject, _) = await PowerwallClient.ReadGatewayCertificateAsync(options.Powerwall.Url, CancellationToken.None);
        options.Powerwall.CertificateThumbprint = thumb;
        notes.Add($"Pinned gateway certificate {thumb} ({subject}).");
    }
    catch (Exception e)
    {
        notes.Add($"Could not reach the gateway to pin its certificate ({e.Message}). Run 'PowerwallUploader.exe pin-cert' later.");
    }
    var json = JsonSerializer.Serialize(options, SettingsJson.Options);
    SecretFile.CreateNew(outPath, json);   // it holds the API key and the gateway password
    Console.WriteLine($"Wrote {outPath}, which only administrators can open");
    notes.ForEach(n => Console.WriteLine("  note: " + n));

    var javaStatus = Path.GetFullPath(Path.Combine(rest[0], "..", "logs", "status.log"));
    var ourStatus = Path.Combine(options.LogDirectory, "status.log");
    if (File.Exists(javaStatus) && !File.Exists(ourStatus))
    {
        Directory.CreateDirectory(options.LogDirectory);
        File.Copy(javaStatus, ourStatus);
        Console.WriteLine($"Copied {javaStatus} -> {ourStatus} so already-sent statuses aren't uploaded again.");
    }
    foreach (var e in options.Validate()) Console.WriteLine("  check: " + e);
    return 0;
}

internal static class SettingsJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };
}
