using System.Globalization;

namespace PvOutput.Core.Config;

/// <summary>Converts the Java build's conf/pvoutput.ini + conf/powerwall.ini into ServiceOptions.</summary>
public static class IniImporter
{
    public static ServiceOptions Import(string confDirectory, List<string> notes)
    {
        var main = ReadProperties(Path.Combine(confDirectory, "pvoutput.ini"));
        var o = new ServiceOptions();
        var p = o.PvOutput;

        if (main.TryGetValue("format", out var format) && !format.Equals("powerwall", StringComparison.OrdinalIgnoreCase))
            notes.Add($"pvoutput.ini format is '{format}': only the powerwall reader has been ported.");

        p.ApiKey = Get(main, "key") ?? "";
        p.SystemId = Int(main, "sid") ?? 0;
        if (Get(main, "dir") is { } dir) o.LogDirectory = dir.Replace('/', '\\');
        else notes.Add($"pvoutput.ini has no dir, so readings and logs go to {o.LogDirectory} (LogDirectory).");
        o.TimeZone = Get(main, "timezone");
        if (Get(main, "endtime") is { } end) p.EndTime = end;
        p.DryRun = Bool(main, "service-dryrun") ?? false;
        if (Get(main, "service-url") is { } url)
        {
            p.ServiceUrl = url.StartsWith("http://pvoutput.org", StringComparison.OrdinalIgnoreCase) ? "https://pvoutput.org" : url;
            if (p.ServiceUrl != url) notes.Add($"service-url {url} upgraded to {p.ServiceUrl} so the API key is encrypted in transit.");
        }
        p.MaxRetriesSoft = Int(main, "max-retries-soft") ?? p.MaxRetriesSoft;
        p.MaxRetriesHard = Int(main, "max-retries-hard") ?? p.MaxRetriesHard;
        p.UploadTemperature = Bool(main, "upload-temperature") ?? p.UploadTemperature;
        p.UploadVoltage = Bool(main, "upload-voltage") ?? p.UploadVoltage;
        if (Int(main, "interval") is int iv) p.StatusIntervalMinutes = iv;

        var pwPath = Path.Combine(confDirectory, "powerwall.ini");
        if (!File.Exists(pwPath)) { notes.Add("powerwall.ini not found; Powerwall section left at defaults."); return o; }
        var pw = ReadProperties(pwPath);
        var w = o.Powerwall;

        if (Get(pw, "url") is { } pwUrl)
        {
            var urls = pwUrl.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            w.Url = urls[0];
            if (urls.Length > 1) notes.Add("powerwall.ini lists several urls; only the first is used.");
        }
        w.LoginUrl = Get(pw, "login-url");
        w.LoginUser = Get(pw, "login-user") ?? w.LoginUser;
        w.LoginPassword = GetExact(pw, "login-pass");
        w.LoginEmail = Get(pw, "login-email");
        w.PollSeconds = Int(pw, "poll") ?? w.PollSeconds;
        var direction = Get(pw, "direction") ?? Get(main, "direction");
        if (direction is not null)
            w.Direction = direction.Equals("out", StringComparison.OrdinalIgnoreCase) ? Direction.Out : Direction.In;
        w.PowerField = Get(pw, "power") ?? w.PowerField;
        w.VoltageField = Get(pw, "voltage");
        w.SocUrl = Get(pw, "soc-url");
        w.SocParameter = Get(pw, "soc-parameter");
        for (var i = 7; i <= 12; i++)
            if (Get(pw, $"v{i}") is { } map) w.Extended[$"v{i}"] = map;
        if (Get(pw, "rule") is not null)
            notes.Add("powerwall.ini has a 'rule' (BeanShell script); rules are not supported and it was ignored.");
        if (w.SocParameter is { } soc && w.Extended.TryGetValue(soc, out var mapped))
            notes.Add($"{soc} is mapped to both '{mapped}' and state of charge; state of charge wins (same as Java).");

        return o;
    }

    /// <summary>
    /// java.util.Properties.load semantics: '#'/'!' comment lines, backslash line continuations, the key ends at the
    /// first unescaped '=', ':' or whitespace, and escapes (\t \n \r \f \uXXXX, \x → x) are decoded in keys and values.
    /// So "login-pass=pw\\x" yields the password pw\x, exactly as the Java service read it.
    /// </summary>
    public static Dictionary<string, string> ReadProperties(string path)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in LogicalLines(File.ReadLines(path)))
        {
            var i = 0;
            var key = new System.Text.StringBuilder();
            while (i < line.Length && line[i] is not ('=' or ':' or ' ' or '\t' or '\f'))
                i = Unescape(line, i, key);
            while (i < line.Length && line[i] is ' ' or '\t' or '\f') i++;
            if (i < line.Length && line[i] is '=' or ':') i++;
            while (i < line.Length && line[i] is ' ' or '\t' or '\f') i++;
            var value = new System.Text.StringBuilder();
            while (i < line.Length) i = Unescape(line, i, value);
            if (key.Length > 0) d[key.ToString()] = value.ToString(); // Java keeps trailing whitespace too
        }
        return d;
    }

    /// <summary>Joins continuation lines (odd number of trailing backslashes) and drops blanks and comments.</summary>
    private static IEnumerable<string> LogicalLines(IEnumerable<string> raw)
    {
        System.Text.StringBuilder? pending = null;
        foreach (var r in raw)
        {
            var line = r.TrimStart(' ', '\t', '\f');
            if (pending is null && (line.Length == 0 || line[0] is '#' or '!')) continue;
            var trailing = line.Length - line.TrimEnd('\\').Length;
            var continues = trailing % 2 == 1;
            (pending ??= new()).Append(continues ? line[..^1] : line);
            if (continues) continue;
            yield return pending.ToString();
            pending = null;
        }
        if (pending is not null) yield return pending.ToString();
    }

    /// <summary>Appends the (possibly escaped) character at s[i] and returns the next index.</summary>
    private static int Unescape(string s, int i, System.Text.StringBuilder sb)
    {
        if (s[i] != '\\' || i + 1 >= s.Length) { sb.Append(s[i]); return i + 1; }
        var c = s[i + 1];
        switch (c)
        {
            case 't': sb.Append('\t'); return i + 2;
            case 'n': sb.Append('\n'); return i + 2;
            case 'r': sb.Append('\r'); return i + 2;
            case 'f': sb.Append('\f'); return i + 2;
            case 'u' when i + 6 <= s.Length && int.TryParse(s.AsSpan(i + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code):
                sb.Append((char)code); return i + 6;
            default: sb.Append(c); return i + 2;
        }
    }

    private static string? Get(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) && v.Trim().Length > 0 ? v.Trim() : null;

    /// <summary>Exact value, whitespace included — for secrets, where Java sent the value as written.</summary>
    private static string? GetExact(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) && v.Length > 0 ? v : null;
    private static int? Int(Dictionary<string, string> d, string k) => Get(d, k) is { } v && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    private static bool? Bool(Dictionary<string, string> d, string k) => Get(d, k) is { } v && bool.TryParse(v, out var b) ? b : null;
}
