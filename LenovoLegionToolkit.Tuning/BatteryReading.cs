namespace LenovoLegionToolkit.Tuning;

/// <summary>What the battery reports at one moment. Null means that it reported nothing usable.</summary>
/// <param name="DischargeWatts">Positive while the battery drains.</param>
public sealed record BatteryReading(bool? OnAc, double? DischargeWatts, double? RemainingWh, double? FullWh)
{
    /// <summary>Converts a Windows BATTERY_STATUS: milliwatts and milliwatt-hours, with a negative rate while discharging.</summary>
    public static BatteryReading FromWindows(uint powerState, uint capacity, int rate, uint fullCapacity)
    {
        const uint powerOnLine = 1, charging = 4, unknownCapacity = uint.MaxValue;
        const int unknownRate = int.MinValue;

        return new(
            (powerState & (powerOnLine | charging)) != 0,
            rate == unknownRate ? null : -rate / 1000.0,
            capacity == unknownCapacity ? null : capacity / 1000.0,
            fullCapacity is 0 or unknownCapacity ? null : fullCapacity / 1000.0);
    }
}
