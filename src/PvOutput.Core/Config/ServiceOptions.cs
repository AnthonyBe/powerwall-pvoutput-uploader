using System.Globalization;

namespace PvOutput.Core.Config;

/// <summary>Root of pvoutput.json. Replaces conf/pvoutput.ini + conf/powerwall.ini.</summary>
public sealed class ServiceOptions
{
    public PvOutputOptions PvOutput { get; set; } = new();
    public PowerwallOptions Powerwall { get; set; } = new();

    /// <summary>Folder for PW0-yyyy-MM-dd.log reading files, status.log and the upload queue (ini: dir).</summary>
    public string LogDirectory { get; set; } = @"C:\ProgramData\PowerwallUploader";

    /// <summary>Ask GitHub once a day whether there's a newer version, and say so in the log. Never installs anything.</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Optional IANA or Windows time zone id (ini: timezone). Empty = Windows local time.</summary>
    public string? TimeZone { get; set; }

    public IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(PvOutput.ApiKey) && !PvOutput.DryRun)
            yield return "PvOutput.ApiKey is required (or set PvOutput.DryRun = true).";
        if (PvOutput.SystemId <= 0 && !PvOutput.DryRun)
            yield return "PvOutput.SystemId must be a positive number.";
        if (PvOutput.StatusIntervalMinutes is not (5 or 10 or 15))
            yield return "PvOutput.StatusIntervalMinutes must be 5, 10 or 15.";
        if (PvOutput.BatchSize is < 1 or > 100)
            yield return "PvOutput.BatchSize must be between 1 and 100.";
        if (!TimeOnly.TryParse(PvOutput.EndTime, CultureInfo.InvariantCulture, out _))
            yield return $"PvOutput.EndTime '{PvOutput.EndTime}' is not a valid HH:mm time.";
        if (string.IsNullOrWhiteSpace(LogDirectory))
            yield return "LogDirectory is required.";
        else if (OperatingSystem.IsWindows() && !Path.IsPathFullyQualified(LogDirectory))   // a service starts in System32
            yield return $"LogDirectory '{LogDirectory}' must be a full path, such as C:\\ProgramData\\PowerwallUploader.";
        // Secrets only ever travel over HTTPS (plain http is allowed for localhost test rigs only).
        if (!IsSecureUrl(PvOutput.ServiceUrl))
            yield return $"PvOutput.ServiceUrl '{PvOutput.ServiceUrl}' must be an https:// URL so the API key is encrypted.";
        if (!IsSecureUrl(Powerwall.Url))
            yield return "Powerwall.Url must be an https:// URL, e.g. https://192.168.91.1/api/meters/aggregates";
        if (!string.IsNullOrWhiteSpace(Powerwall.LoginUrl) && !IsSecureUrl(Powerwall.LoginUrl))
            yield return "Powerwall.LoginUrl must be an https:// URL so the gateway password is encrypted.";
        if (!string.IsNullOrWhiteSpace(Powerwall.SocUrl) && !IsSecureUrl(Powerwall.SocUrl))
            yield return "Powerwall.SocUrl must be an https:// URL.";
        if (!string.IsNullOrWhiteSpace(Powerwall.CertificateThumbprint) && NormalizeThumbprint(Powerwall.CertificateThumbprint).Length != 40)
            yield return "Powerwall.CertificateThumbprint must be a SHA-1 thumbprint (40 hex characters). Run 'PowerwallUploader.exe pin-cert' to get it.";
        if (Powerwall.PollSeconds < 10)
            yield return "Powerwall.PollSeconds must be at least 10.";
        if (Powerwall.Direction is not (Direction.In or Direction.Out))
            yield return "Powerwall.Direction must be 'In' (consumption/load) or 'Out' (generation/solar).";
        if (Powerwall.SocParameter is { Length: > 0 } p && ExtendedSlot.Parse(p) is null)
            yield return $"Powerwall.SocParameter '{p}' must be one of v7..v12.";
        foreach (var (slot, path) in Powerwall.Extended)
        {
            if (ExtendedSlot.Parse(slot) is null) yield return $"Powerwall.Extended key '{slot}' must be one of v7..v12.";
            if (path.Split('.').Length != 2) yield return $"Powerwall.Extended.{slot} '{path}' must look like 'battery.instant_power'.";
        }
        if (!string.IsNullOrEmpty(TimeZone) && !TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone, out _))
            yield return $"TimeZone '{TimeZone}' is not a known time zone id.";
    }

    public static bool IsSecureUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u)
        && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback));

    public static string NormalizeThumbprint(string thumbprint) =>
        new(thumbprint.Where(Uri.IsHexDigit).Select(char.ToUpperInvariant).ToArray());

    public TimeZoneInfo ResolveTimeZone() =>
        string.IsNullOrEmpty(TimeZone) ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(TimeZone);
}

public sealed class PvOutputOptions
{
    public string ApiKey { get; set; } = "";
    public int SystemId { get; set; }

    /// <summary>ini: service-url. The Java build used plain http; HTTPS keeps the API key off the wire.</summary>
    public string ServiceUrl { get; set; } = "https://pvoutput.org";

    /// <summary>ini: service-dryrun. Logs what would be sent without calling PVOutput.</summary>
    public bool DryRun { get; set; }

    public int StatusIntervalMinutes { get; set; } = 5;

    /// <summary>ini: endtime. Statuses after this time of day are not uploaded.</summary>
    public string EndTime { get; set; } = "23:55";

    /// <summary>Statuses per addbatchstatus call. 30 is the free-account limit, 100 with donation.</summary>
    public int BatchSize { get; set; } = 30;

    /// <summary>ini: max-retries-soft. After this many failed uploads in a row, try every 5 minutes instead of every minute. After a
    /// rate limit or a refused API key, it's every 5 minutes from the start.</summary>
    public int MaxRetriesSoft { get; set; } = 30;

    /// <summary>
    /// ini: max-retries-hard. A status is dropped after PVOutput has rejected it, or left it out of its reply, this many
    /// times. Unlike the Java build, uploads that fail for another reason don't count, so an outage can't lose data.
    /// </summary>
    public int MaxRetriesHard { get; set; } = 40;

    /// <summary>Statuses older than this are dropped (PVOutput accepts 14 days, 90 with donation).</summary>
    public int MaxHistoryDays { get; set; } = 14;

    /// <summary>
    /// On startup, unsent readings are re-queued from the reading logs, as far back as status.log goes (up to
    /// MaxHistoryDays), and at least this many hours.
    /// </summary>
    public int CatchUpHours { get; set; } = 24;

    public bool UploadTemperature { get; set; } = true;
    public bool UploadVoltage { get; set; } = true;
}

public enum Direction { In, Out }

public sealed class PowerwallOptions
{
    /// <summary>ini: url — the meters/aggregates endpoint.</summary>
    public string Url { get; set; } = "https://192.168.91.1/api/meters/aggregates";
    public string? LoginUrl { get; set; }
    public string LoginUser { get; set; } = "customer";
    public string? LoginPassword { get; set; }
    public string? LoginEmail { get; set; }

    public int PollSeconds { get; set; } = 300;

    /// <summary>In = consumption (reads the 'load' meter). Out = generation (reads the 'solar' meter).</summary>
    public Direction Direction { get; set; } = Direction.In;

    /// <summary>ini: power — field read from the meter for power (W).</summary>
    public string PowerField { get; set; } = "instant_power";

    /// <summary>ini: voltage — field read from the meter for voltage. Empty = don't read voltage.</summary>
    public string? VoltageField { get; set; }

    /// <summary>ini: soc-url — system_status/soe endpoint for battery state of charge.</summary>
    public string? SocUrl { get; set; }

    /// <summary>ini: soc-parameter — v7..v12 slot for state of charge (%).</summary>
    public string? SocParameter { get; set; }

    /// <summary>ini: v7..v12 = meter.field, e.g. "v7": "battery.instant_power".</summary>
    public Dictionary<string, string> Extended { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// SHA-1 thumbprint of the gateway's (self-signed) certificate. When set, only that certificate is trusted.
    /// `PowerwallUploader.exe pin-cert` and `import-ini` fill it in. This is the recommended setting.
    /// </summary>
    public string? CertificateThumbprint { get; set; }

    /// <summary>
    /// Insecure opt-in: trust any certificate the gateway presents (what the Java build did). Off by default,
    /// because anyone on the network could then impersonate the gateway and receive LoginPassword.
    /// </summary>
    public bool AllowSelfSignedCertificate { get; set; }

    /// <summary>File name prefix of the reading logs; PW + reader index 0 matches the Java build (PW0-...).</summary>
    public string LogFilePrefix { get; set; } = "PW0";
}

public static class ExtendedSlot
{
    /// <summary>Returns 7..12 for "v7".."v12", otherwise null.</summary>
    public static int? Parse(string? s) =>
        s is { Length: 2 or 3 } && (s[0] is 'v' or 'V') && int.TryParse(s.AsSpan(1), out var n) && n is >= 7 and <= 12 ? n : null;
}
