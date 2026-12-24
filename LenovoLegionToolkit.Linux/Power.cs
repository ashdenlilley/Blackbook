using System;
using System.Collections.Generic;
using System.Linq;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Linux;

/// <summary>The laptop battery, its charging control and the AC adapter.</summary>
public sealed class Power
{
    public const string ChargingUnavailable = "not exposed by this kernel (needs the ideapad_laptop driver: Linux 4.14 or newer for conservation mode, 6.17 or newer for charge types)";
    public const string LongLife = "Long_Life";
    public const string Standard = "Standard";

    private readonly Sysfs _sysfs;
    private readonly string? _battery;
    private readonly string[] _adapters;
    private readonly string? _conservationPath;

    public Power(Sysfs sysfs)
    {
        _sysfs = sysfs;

        var supplies = sysfs.Directories("sys/class/power_supply");
        // Scope "Device" marks batteries of mice and other peripherals.
        _battery = supplies.FirstOrDefault(s => sysfs.Read($"{s}/type") == "Battery" && sysfs.Read($"{s}/scope") != "Device");
        _adapters = supplies.Where(s => sysfs.Read($"{s}/type") == "Mains").ToArray();

        _conservationPath = sysfs.Directories("sys/bus/platform/devices")
            .Where(d => d.Contains("/VPC2004:"))
            .Select(d => $"{d}/conservation_mode")
            .FirstOrDefault(sysfs.Exists);

        ChargeTypes = (_battery is null ? null : sysfs.Read($"{_battery}/charge_types"))
            ?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim('[', ']')).ToArray() ?? [];
    }

    public bool? AcOnline => _adapters
        .Select(s => _sysfs.ReadNumber($"{s}/online"))
        .Where(online => online is not null)
        .Aggregate((bool?)null, (any, online) => any == true || online != 0);

    public string? BatteryName => _battery?.Split('/')[^1];
    public long? Percent => ReadBattery("capacity");
    public string? BatteryStatus => _battery is null ? null : _sysfs.Read($"{_battery}/status");

    /// <summary>Charging or discharging rate; the kernel reports microwatts, or microamps and microvolts.</summary>
    public double? Watts =>
        ReadBattery("power_now") is { } microwatts ? microwatts / 1e6
        : ReadBattery("current_now") is { } microamps && ReadBattery("voltage_now") is { } microvolts ? microamps / 1e6 * (microvolts / 1e6)
        : null;

    /// <summary>The battery status also covers USB-C power, which is not a "Mains" supply.</summary>
    public BatteryReading ReadDrain() => new(
        BatteryStatus switch
        {
            "Charging" or "Full" or "Not charging" => true,
            "Discharging" => AcOnline ?? false,
            _ => AcOnline
        },
        // Some drivers report a negative rate while discharging.
        Watts is { } watts ? Math.Abs(watts) : null,
        WattHours("now"),
        WattHours("full") is > 0 and var full ? full : null);

    public IReadOnlyList<string> ChargeTypes { get; }

    /// <summary>The kernel marks the active type with brackets: "Fast [Standard] Long_Life".</summary>
    public string? ChargeType => _battery is null
        ? null
        : _sysfs.Read($"{_battery}/charge_types")?.Split(' ').FirstOrDefault(t => t.StartsWith('['))?.Trim('[', ']');

    public bool? Conservation => ChargeTypes.Contains(LongLife)
        ? ChargeType is { } type ? type == LongLife : null
        : ConservationFile switch { "1" => true, "0" => false, _ => null };

    private string? ConservationFile => _conservationPath is null ? null : _sysfs.Read(_conservationPath);

    public Change SetChargeType(string type)
    {
        if (ChargeTypes.Count == 0)
            throw new CommandException($"Charge types are {ChargingUnavailable}.");
        if (!ChargeTypes.Contains(type))
            throw new CommandException($"Charge type \"{type}\" is not offered. Choices: {string.Join(", ", ChargeTypes)}.");

        var previous = ChargeType ?? throw new CommandException("The current charge type cannot be read, so it could not be restored. Nothing was changed.");
        return new("charge type", $"{_battery}/charge_types", previous, type, () => ChargeType);
    }

    /// <summary>Returns null when conservation already is in the requested state.</summary>
    public Change? SetConservation(bool on)
    {
        if (ChargeTypes.Count == 0 && _conservationPath is null)
            throw new CommandException($"Battery conservation is {ChargingUnavailable}.");

        // Also keeps fast charging when conservation is turned off while it is not on.
        if (Conservation == on)
            return null;

        if (ChargeTypes.Contains(LongLife))
            return SetChargeType(on ? LongLife : Standard);

        if (_conservationPath is null)
            throw new CommandException("The battery does not offer the Long_Life charge type, so conservation cannot be changed.");
        if (Conservation is not { } previous)
            throw new CommandException("The current conservation mode cannot be read, so it could not be restored. Nothing was changed.");

        return new("conservation mode", _conservationPath, previous ? "1" : "0", on ? "1" : "0", () => ConservationFile);
    }

    /// <summary>Microwatt-hours, or microamp-hours at the design voltage, which Windows uses for such batteries as well.</summary>
    private double? WattHours(string which) =>
        ReadBattery($"energy_{which}") is { } microwattHours ? microwattHours / 1e6
        : ReadBattery($"charge_{which}") is { } microampHours && ReadBattery("voltage_min_design") is { } microvolts ? microampHours / 1e6 * (microvolts / 1e6)
        : null;

    private long? ReadBattery(string file) => _battery is null ? null : _sysfs.ReadNumber($"{_battery}/{file}");
}
