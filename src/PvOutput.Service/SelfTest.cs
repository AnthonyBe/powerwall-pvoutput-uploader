using System.Globalization;
using PvOutput.Core.Config;
using PvOutput.Core.Model;
using PvOutput.Core.Powerwall;
using PvOutput.Core.Updates;
using PvOutput.Core.Upload;

namespace PvOutput.Service;

/// <summary>`PowerwallUploader.exe test`: reads the gateway once and checks PVOutput credentials. Uploads nothing.</summary>
public static class SelfTest
{
    public static async Task<int> RunAsync(IServiceProvider sp)
    {
        var settings = sp.GetRequiredService<ServiceOptions>();
        var zone = sp.GetRequiredService<TimeZoneInfo>();
        var ok = true;

        Console.WriteLine($"Version: {typeof(SelfTest).Assembly.GetName().Version?.ToString(3)} {sp.GetRequiredService<UpdateChecker>().Summary}");
        Console.WriteLine($"Gateway: {settings.Powerwall.Url}");
        try
        {
            var (aggregates, soe) = await sp.GetRequiredService<IPowerwallSource>().FetchAsync(CancellationToken.None);
            var r = new PowerwallParser(settings.Powerwall, zone).Parse(aggregates, soe, DateTimeOffset.UtcNow, w => Console.WriteLine("  warning: " + w));
            if (r is null) { ok = false; Console.WriteLine("  FAILED: no usable reading"); }
            else
            {
                var slot = new Slotting(settings.PvOutput.StatusIntervalMinutes, settings.Powerwall.PollSeconds, TimeOnly.Parse(settings.PvOutput.EndTime, CultureInfo.InvariantCulture)).SlotFor(r.Time);
                var line = new StatusFormatter(settings.Powerwall.Direction, settings.PvOutput.UploadTemperature, settings.PvOutput.UploadVoltage).Format(new Status(slot, r));
                Console.WriteLine($"  OK  reading at {r.Time:yyyy-MM-dd HH:mm:ss}, power {r.Power} W");
                Console.WriteLine($"  would upload: {line}");
            }
        }
        catch (Exception e) { ok = false; Console.WriteLine("  FAILED: " + e.Message); }

        Console.WriteLine($"PVOutput: {settings.PvOutput.ServiceUrl} system {settings.PvOutput.SystemId}");
        try { Console.WriteLine("  OK  " + PvOutputClient.NameAndSize(await sp.GetRequiredService<IPvOutputApi>().GetSystemAsync(CancellationToken.None))); }
        catch (Exception e) { ok = false; Console.WriteLine("  FAILED: " + e.Message); }

        return ok ? 0 : 1;
    }
}
