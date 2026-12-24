using System.Globalization;

namespace PvOutput.Core.Storage;

/// <summary>
/// Ledger of slots PVOutput has accepted, same format as the Java build's logs/status.log
/// ("yyyyMMddHHmmss,0,1"), so the Java file can be copied over to avoid re-uploading history.
/// </summary>
public sealed class SentLog
{
    private readonly string _path;
    private readonly HashSet<DateTime> _sent = [];
    private readonly List<DateTime> _unwritten = [];
    private readonly Lock _gate = new();

    public SentLog(string path, DateTime keepSince)
    {
        _path = path;
        if (!File.Exists(path)) return;

        var kept = new List<string>();
        (DateTime Slot, string Line)? newest = null;
        foreach (var line in File.ReadLines(path))
        {
            var f = line.Split(',');
            if (!DateTime.TryParseExact(f[0], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) continue;
            if (newest is null || t > newest.Value.Slot) newest = (t, line);
            if (t >= keepSince && _sent.Add(t)) kept.Add(line);
        }
        // After a very long outage they're all old. The newest still shows that everything after it is unsent.
        if (kept.Count == 0 && newest is { } last && _sent.Add(last.Slot)) kept.Add(last.Line);
        // Prune old entries so the file doesn't grow forever (the Java file reached 4,600+ lines).
        // Write a temp file beside it and swap it in, so a crash mid-write can't lose the ledger.
        var temp = path + ".tmp";
        File.WriteAllLines(temp, kept);
        File.Move(temp, path, overwrite: true);
    }

    public int Count { get { lock (_gate) return _sent.Count; } }

    /// <summary>The oldest slot on record, or null if there are none. Anything later that isn't recorded wasn't sent.</summary>
    public DateTime? Oldest { get { lock (_gate) return _sent.Count > 0 ? _sent.Min() : null; } }

    public bool Contains(DateTime slot) { lock (_gate) return _sent.Contains(slot); }

    /// <summary>Records a slot. Throws if status.log can't be written, but still remembers the slot until a restart.</summary>
    public void MarkSent(DateTime slot)
    {
        lock (_gate)
        {
            // Remembered even if it can't be written, because PVOutput has it. The next call writes it too.
            if (_sent.Add(slot)) _unwritten.Add(slot);
            if (_unwritten.Count == 0) return;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            File.AppendAllLines(_path, _unwritten.Select(s => s.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ",0,1"));
            _unwritten.Clear();
        }
    }
}
