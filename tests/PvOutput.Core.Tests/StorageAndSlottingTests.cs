using System.Globalization;
using PvOutput.Core.Config;
using PvOutput.Core.Model;
using PvOutput.Core.Storage;
using PvOutput.Core.Upload;

namespace PvOutput.Core.Tests;

internal static class Unexpected
{
    /// <summary>For reading days whose files must all be readable.</summary>
    public static void File(string path, Exception e) => Assert.Fail($"Couldn't read {path}: {e.Message}");
}

public sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("pvo-test-").FullName;
    public void Dispose() => Directory.Delete(Path, recursive: true);
}

public class ReadingLogTests
{
    private const string JavaLine = "20261203;10:05:33;-1000.0;236.4;3422;-1.000;-1.000;-70.000;3422.649;48080189.609;207.010;10.017;3335.810";

    [Fact]
    public void Java_line_round_trips_exactly() =>
        Assert.Equal(JavaLine, ReadingLog.ToLine(ReadingLog.ParseLine(JavaLine)!));

    [Fact]
    public void Unset_extended_values_are_written_as_NaN_and_read_back()
    {
        var r = new Reading { Time = new DateTime(2026, 12, 3, 1, 2, 3), Power = 5 };
        var line = ReadingLog.ToLine(r);
        Assert.EndsWith(";NaN;NaN;NaN;NaN;NaN;NaN", line);
        Assert.All(ReadingLog.ParseLine(line)!.Extended, v => Assert.True(double.IsNaN(v)));
    }

    [Theory]
    [InlineData(ReadingLog.Header)]
    [InlineData("")]
    [InlineData("20261203;10:05:33;x;236.4;3422;-1;-1")]
    [InlineData("2026-12-03;10:05:33;-1000.0;236.4;3422;-1;-1")]
    public void Header_and_corrupt_lines_are_ignored(string line) => Assert.Null(ReadingLog.ParseLine(line));

    [Fact]
    public void Append_writes_header_once_and_skips_stale_readings()
    {
        using var dir = new TempDir();
        var log = new ReadingLog(dir.Path, "PW0");
        var t = new DateTime(2026, 12, 3, 10, 5, 33);

        Assert.True(log.Append(new Reading { Time = t, Power = 1 }));
        Assert.False(log.Append(new Reading { Time = t, Power = 2 }));            // gateway didn't update
        Assert.False(log.Append(new Reading { Time = t.AddSeconds(-1), Power = 3 }));
        Assert.True(log.Append(new Reading { Time = t.AddMinutes(5), Power = 4 }));

        var lines = File.ReadAllLines(Path.Combine(dir.Path, "PW0-2026-12-03.log"));
        Assert.Equal(ReadingLog.Header, lines[0]);
        Assert.Equal(3, lines.Length);
        Assert.Equal([1, 4], log.ReadDay(new DateOnly(2026, 12, 3), Unexpected.File).Select(r => r.Power));
    }

    [Fact]
    public void New_instance_continues_after_existing_file_without_duplicates()
    {
        using var dir = new TempDir();
        var t = new DateTime(2026, 12, 3, 10, 5, 33);
        new ReadingLog(dir.Path, "PW0").Append(new Reading { Time = t, Power = 1 });
        Assert.False(new ReadingLog(dir.Path, "PW0").Append(new Reading { Time = t, Power = 1 })); // e.g. after a restart
    }

    [Theory]
    [InlineData("en-AU")]
    [InlineData("th-TH")]   // Buddhist calendar: 2569
    [InlineData("ar-SA")]   // Islamic calendar: 1448
    public void File_names_do_not_depend_on_the_language(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try { Assert.Equal("PW0-2026-12-24.log", Path.GetFileName(new ReadingLog("logs", "PW0").PathFor(new DateOnly(2026, 12, 24)))); }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Readings_saved_under_a_name_from_another_calendar_are_still_found()
    {
        using var dir = new TempDir();
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("th-TH");
        try
        {
            File.WriteAllLines(Path.Combine(dir.Path, "PW0-2569-12-03.log"), [JavaLine]);   // as 2.0.1 named it
            var log = new ReadingLog(dir.Path, "PW0");
            Assert.True(log.Append(new Reading { Time = new DateTime(2026, 12, 3, 10, 10, 33), Power = 7 }));
            Assert.Equal([3422, 7], log.ReadDay(new DateOnly(2026, 12, 3), Unexpected.File).Select(r => r.Power));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Theory]
    [InlineData("PW0-2569-12-03.log", 7)]      // the old name is locked, so only the new file is read
    [InlineData("PW0-2026-12-03.log", 3422)]   // and the other way round
    public void One_locked_file_does_not_hide_the_other(string locked, int power)
    {
        using var dir = new TempDir();
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("th-TH");
        try
        {
            var r = new Reading { Time = new DateTime(2026, 12, 3, 10, 10, 33), Power = 7 };
            File.WriteAllLines(Path.Combine(dir.Path, "PW0-2569-12-03.log"), [JavaLine]);
            File.WriteAllLines(Path.Combine(dir.Path, "PW0-2026-12-03.log"), [ReadingLog.ToLine(r)]);
            using var held = new FileStream(Path.Combine(dir.Path, locked), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            var unreadable = new List<string>();
            var readings = new ReadingLog(dir.Path, "PW0").ReadDay(new DateOnly(2026, 12, 3), (file, _) => unreadable.Add(Path.GetFileName(file)));

            Assert.Equal([power], readings.Select(x => x.Power));
            Assert.Equal([locked], unreadable);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Locked_old_file_does_not_stop_a_reading_from_being_saved()
    {
        using var dir = new TempDir();
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("th-TH");
        try
        {
            using var held = new FileStream(Path.Combine(dir.Path, "PW0-2569-12-03.log"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            Assert.True(new ReadingLog(dir.Path, "PW0").Append(new Reading { Time = new DateTime(2026, 12, 3, 10, 10, 33), Power = 7 }));
            Assert.True(File.Exists(Path.Combine(dir.Path, "PW0-2026-12-03.log")));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Missing_day_reads_as_empty()
    {
        using var dir = new TempDir();
        Assert.Empty(new ReadingLog(dir.Path, "PW0").ReadDay(new DateOnly(2020, 1, 1), Unexpected.File));
    }
}

public class SentLogTests
{
    [Fact]
    public void Reads_java_status_log_prunes_old_entries_and_appends()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "status.log");
        File.WriteAllLines(path, ["20201116155000,0,1", "20201116155500,0,1", "20261203102000,0,1", "garbage", "20261203102000,0,1"]);

        var log = new SentLog(path, keepSince: new DateTime(2026, 11, 1));
        Assert.Equal(2, log.Count);
        Assert.True(log.Contains(new DateTime(2026, 12, 3, 10, 20, 0)));
        Assert.Equal(new DateTime(2020, 11, 16, 15, 55, 0), log.Oldest);   // the last one before the cut-off stays

        log.MarkSent(new DateTime(2026, 12, 3, 10, 25, 0));
        log.MarkSent(new DateTime(2026, 12, 3, 10, 25, 0)); // idempotent
        Assert.Equal(["20201116155500,0,1", "20261203102000,0,1", "20261203102500,0,1"], File.ReadAllLines(path));
    }

    [Fact]
    public void Pruning_leaves_no_temp_file_behind()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "status.log");
        File.WriteAllLines(path, ["20261203102000,0,1"]);
        _ = new SentLog(path, DateTime.MinValue);
        Assert.Equal(["status.log"], Directory.GetFiles(dir.Path).Select(Path.GetFileName));
    }

    [Fact]
    public void Failed_write_is_remembered_and_written_with_the_next_one()
    {
        using var dir = new TempDir();
        var blocker = Path.Combine(dir.Path, "blocked");
        File.WriteAllText(blocker, "a file where the ledger's folder should be");
        var path = Path.Combine(blocker, "status.log");
        var log = new SentLog(path, DateTime.MinValue);
        var slot = new DateTime(2026, 12, 3, 10, 5, 0);

        Assert.ThrowsAny<IOException>(() => log.MarkSent(slot));
        Assert.True(log.Contains(slot));             // PVOutput has it, so it isn't sent again...

        File.Delete(blocker);
        log.MarkSent(slot.AddMinutes(5));            // ...and the next write catches up
        Assert.Equal(["20261203100500,0,1", "20261203101000,0,1"], File.ReadAllLines(path));
    }

    [Fact]
    public void Missing_file_is_created_on_first_send()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "sub", "status.log");
        var log = new SentLog(path, DateTime.MinValue);
        log.MarkSent(new DateTime(2026, 1, 1, 0, 5, 0));
        Assert.True(File.Exists(path));
    }
}

public class SlottingTests
{
    private readonly Slotting _s = new(5, 300, new TimeOnly(23, 55));

    [Theory]
    [InlineData("2026-12-01 22:29:42", "2026-12-01 22:30")] // seen in Java logs
    [InlineData("2026-12-03 10:05:33", "2026-12-03 10:05")] // seen in Java logs
    [InlineData("2026-11-22 17:47:30", "2026-11-22 17:45")] // seen in Java logs: seconds are ignored
    [InlineData("2026-11-22 17:52:30", "2026-11-22 17:50")] // seen in Java logs
    [InlineData("2026-12-03 10:02:59", "2026-12-03 10:00")]
    [InlineData("2026-12-03 10:03:00", "2026-12-03 10:05")]
    [InlineData("2026-12-01 23:59:44", "2026-12-02 00:00")] // crosses midnight
    public void Rounds_to_nearest_slot(string time, string slot) =>
        Assert.Equal(DateTime.Parse(slot, CultureInfo.InvariantCulture), _s.SlotFor(DateTime.Parse(time, CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("23:55", true)]
    [InlineData("23:50", true)]
    [InlineData("00:05", true)]
    [InlineData("00:00", false)] // never sent by Java
    public void End_time(string slot, bool within) =>
        Assert.Equal(within, _s.IsWithinEndTime(DateTime.Parse("2026-12-03 " + slot, CultureInfo.InvariantCulture)));

    [Fact]
    public void End_time_excludes_slots_after_it()
    {
        var s = new Slotting(5, 300, new TimeOnly(18, 0));
        Assert.False(s.IsWithinEndTime(DateTime.Parse("2026-12-03 18:05", CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void Slow_poll_sends_as_soon_as_slot_time_arrives()
    {
        var slot = DateTime.Parse("2026-12-03 22:30", CultureInfo.InvariantCulture);
        Assert.False(_s.IsReady(slot, slot.AddSeconds(-10)));
        Assert.True(_s.IsReady(slot, slot));
    }

    [Fact]
    public void Fast_poll_waits_for_the_slot_window_to_close()
    {
        var fast = new Slotting(5, 60, new TimeOnly(23, 55));
        var slot = DateTime.Parse("2026-12-03 22:30", CultureInfo.InvariantCulture);
        // A 10:02:50 reading still belongs to the 10:00 slot (whole-minute rounding), so wait for 10:03:00.
        Assert.False(fast.IsReady(slot, slot.AddMinutes(2.5)));
        Assert.False(fast.IsReady(slot, slot.AddMinutes(3).AddSeconds(-1)));
        Assert.True(fast.IsReady(slot, slot.AddMinutes(3)));
        Assert.Equal(fast.SlotFor(slot.AddMinutes(3)), slot.AddMinutes(5)); // ... which is exactly when readings move on
    }
}

public class FormatTests
{
    [Theory]
    [InlineData(-70.0, "-70")]
    [InlineData(0.0, "0")]
    [InlineData(3335.81, "3335.81")]
    [InlineData(48080189.609, "48080189.609")] // Java Double.toString would give 4.8080189609E7; Java used DecimalFormat
    [InlineData(1.23456, "1.235")]
    public void Upload_extended_format(double v, string expected) => Assert.Equal(expected, Format.UpToThreeDp(v));

    [Fact]
    public void Negative_zero_is_never_printed()
    {
        Assert.Equal("0", Format.UpToThreeDp(-0.0));
        Assert.Equal("0", Format.UpToThreeDp(-0.0001));
        Assert.Equal("0.000", Format.ThreeDp(-0.0));
    }

    [Fact]
    public void Formatter_sends_blank_for_unset_values_and_disabled_fields()
    {
        var r = new Reading { Time = DateTime.Parse("2026-12-03 10:05", CultureInfo.InvariantCulture), Power = 100, Voltage = 240.04 };
        var line = new StatusFormatter(Direction.In, uploadTemperature: false, uploadVoltage: true).Format(new Status(r.Time, r));
        Assert.Equal("20261203,10:05,-1,-1,-1.0,100,,240.0,,,,,,", line);
    }

    [Fact]
    public void Formatter_out_direction_puts_power_in_generation_columns()
    {
        var r = new Reading { Time = DateTime.Parse("2026-12-03 10:05", CultureInfo.InvariantCulture), Power = 3335 };
        var line = new StatusFormatter(Direction.Out, true, true).Format(new Status(r.Time, r));
        Assert.StartsWith("20261203,10:05,-1,3335,-1.0,-1,-1000.0,-1.0", line);
    }
}
