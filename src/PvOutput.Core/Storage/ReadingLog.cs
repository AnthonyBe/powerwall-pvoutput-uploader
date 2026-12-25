using System.Globalization;
using System.Text;
using PvOutput.Core.Model;

namespace PvOutput.Core.Storage;

/// <summary>
/// Daily reading files, format identical to the Java build (e.g. PW0-2026-12-03.log):
/// <code>
/// DATE;TIME;TEMPERATURE;VOLTAGE;POWER;ENERGY;TOTAL;V7;V8;V9;V10;V11;V12
/// 20261203;10:05:33;-1000.0;236.4;3422;-1.000;-1.000;-70.000;3422.649;48080189.609;207.010;10.017;3335.810
/// </code>
/// These files double as the durable upload queue: on startup unsent slots are rebuilt from them.
/// </summary>
public sealed class ReadingLog(string directory, string prefix)
{
    public const string Header = "DATE;TIME;TEMPERATURE;VOLTAGE;POWER;ENERGY;TOTAL;V7;V8;V9;V10;V11;V12";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private DateTime? _lastSaved;

    public string PathFor(DateOnly day) => Path.Combine(directory, $"{prefix}-{day.ToString("yyyy-MM-dd", Inv)}.log");

    public static string ToLine(Reading r)
    {
        var sb = new StringBuilder(160);
        sb.Append(r.Time.ToString("yyyyMMdd;HH:mm:ss", Inv)).Append(';')
          .Append(Format.OneDp(r.Temperature)).Append(';')
          .Append(Format.OneDp(r.Voltage)).Append(';')
          .Append(r.Power.ToString(Inv)).Append(';')
          .Append(Format.ThreeDp(r.Energy)).Append(';')
          .Append(Format.ThreeDp(r.EnergyLifetime));
        foreach (var v in r.Extended) sb.Append(';').Append(Format.ThreeDp(v));
        return sb.ToString();
    }

    public static Reading? ParseLine(string line)
    {
        var f = line.Split(';');
        if (f.Length < 7 || f[0] == "DATE") return null;
        if (!DateTime.TryParseExact(f[0] + f[1], "yyyyMMddHH:mm:ss", Inv, DateTimeStyles.None, out var time)) return null;
        if (!Format.TryParse(f[2], out var temp) || !Format.TryParse(f[3], out var volt)
            || !int.TryParse(f[4], NumberStyles.Integer, Inv, out var power)
            || !Format.TryParse(f[5], out var energy) || !Format.TryParse(f[6], out var total)) return null;

        var ext = new double[6];
        for (var i = 0; i < 6; i++)
            ext[i] = 7 + i < f.Length && Format.TryParse(f[7 + i], out var x) ? x : double.NaN;

        return new Reading { Time = time, Temperature = temp, Voltage = volt, Power = power, Energy = energy, EnergyLifetime = total, Extended = ext };
    }

    /// <summary>
    /// Appends a reading. Like the Java writer, a reading is skipped unless it is newer than the
    /// last one saved (the gateway repeats last_communication_time when the meter hasn't updated).
    /// </summary>
    public bool Append(Reading r)
    {
        // An unreadable file mustn't stop new readings from being saved.
        _lastSaved ??= ReadDay(DateOnly.FromDateTime(r.Time), (_, _) => { }) is { Count: > 0 } saved ? saved[^1].Time : null;
        if (_lastSaved is DateTime last && r.Time <= last) return false;

        Directory.CreateDirectory(directory);
        var path = PathFor(DateOnly.FromDateTime(r.Time));
        var isNew = !File.Exists(path) || new FileInfo(path).Length == 0;
        using (var w = new StreamWriter(path, append: true, new UTF8Encoding(false)))
        {
            if (isNew) w.WriteLine(Header);
            w.WriteLine(ToLine(r));
        }
        _lastSaved = r.Time;
        return true;
    }

    /// <param name="day">The day to read.</param>
    /// <param name="unreadable">Called for each file that can't be read, so that the others still are.</param>
    public IReadOnlyList<Reading> ReadDay(DateOnly day, Action<string, Exception> unreadable)
    {
        var path = PathFor(day);
        // Up to 2.0.1, the year in the name followed the computer's calendar, for example 2569 in Thailand.
        var oldPath = Path.Combine(directory, $"{prefix}-{day.ToString("yyyy-MM-dd", CultureInfo.CurrentCulture)}.log");
        string[] files = oldPath == path ? [path] : [oldPath, path];
        var readings = new List<Reading>();
        foreach (var file in files)
        {
            try { readings.AddRange(ReadFile(file)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { unreadable(file, e); }
        }
        return files.Length == 1 ? readings : [.. readings.OrderBy(r => r.Time)];
    }

    private static List<Reading> ReadFile(string path)
    {
        if (!File.Exists(path)) return [];
        // FileShare.ReadWrite so we can read while the (old Java or our own) writer has it open.
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs);
        var list = new List<Reading>();
        while (sr.ReadLine() is { } line)
            if (ParseLine(line) is { } r) list.Add(r);
        return list;
    }
}
