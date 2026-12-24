using System.Globalization;

namespace PvOutput.Core.Model;

/// <summary>
/// One sample from a device, equivalent to the Java org.pvoutput.integration.Output.
/// Sentinel defaults match the Java build so files and uploads stay byte-compatible:
/// temperature -1000, voltage -1, energy -1, extended values NaN (= not set).
/// </summary>
public sealed record Reading
{
    public const double NoTemperature = -1000;
    public const double NoVoltage = -1;
    public const double NoEnergy = -1;

    /// <summary>Local wall-clock time of the sample (in the configured time zone).</summary>
    public required DateTime Time { get; init; }
    public int Power { get; init; }
    public double Energy { get; init; } = NoEnergy;
    public double EnergyLifetime { get; init; } = NoEnergy;
    public double Temperature { get; init; } = NoTemperature;
    public double Voltage { get; init; } = NoVoltage;

    /// <summary>Extended parameters v7..v12 by index 0..5. NaN = not set.</summary>
    public double[] Extended { get; init; } = [double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN];

    public double V(int slot) => Extended[slot - 7];

    public Reading WithExtended(int slot, double value)
    {
        var copy = (double[])Extended.Clone();
        copy[slot - 7] = value;
        return this with { Extended = copy };
    }
}

/// <summary>A status ready to send to PVOutput for one interval slot.</summary>
public sealed record Status(DateTime Slot, Reading Reading)
{
    public string Key => Slot.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
}
