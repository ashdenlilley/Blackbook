using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace LenovoLegionToolkit.Linux;

/// <summary>What the kernel reports right now. Null means it reports nothing; <see cref="Unavailable"/> says why.</summary>
public sealed record Status(
    string? Vendor,
    string? Model,
    string? ProductName,
    string? BiosVersion,
    string? BiosDate,
    string? Kernel,
    string? PowerMode,
    IReadOnlyList<string> PowerModeChoices,
    IReadOnlyList<LimitStatus> PowerLimits,
    string? ChargeType,
    IReadOnlyList<string> ChargeTypeChoices,
    bool? Conservation,
    BatteryStatus? Battery,
    IReadOnlyList<Fan> Fans,
    bool? AcOnline,
    GpuStatus? Gpu,
    IReadOnlyDictionary<string, string> Unavailable)
{
    private const string Unknown = "unknown";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <param name="openGpu">Null leaves the GPU out: a process that has opened its driver library keeps it awake.</param>
    public static Status Read(Sysfs sysfs, Func<string, INvidiaGpu>? openGpu)
    {
        var mode = Linux.PowerMode.Find(sysfs);
        var limits = PowerLimit.FindAll(sysfs);
        var power = new Power(sysfs);
        var fans = Fan.FindAll(sysfs);

        var unavailable = new Dictionary<string, string>();
        if (mode is null)
            unavailable["powerMode"] = Linux.PowerMode.Unavailable;
        if (limits.Count == 0)
            unavailable["powerLimits"] = PowerLimit.Unavailable;
        if (power.ChargeType is null && power.Conservation is null)
            unavailable["charging"] = Power.ChargingUnavailable;
        if (power.BatteryName is null)
            unavailable["battery"] = "no battery reported";
        if (fans.Count == 0)
            unavailable["fans"] = Fan.Unavailable;
        if (power.AcOnline is null)
            unavailable["acOnline"] = "no AC adapter reported";

        return new(
            sysfs.Read("sys/class/dmi/id/sys_vendor"),
            sysfs.Read("sys/class/dmi/id/product_version"),
            sysfs.Read("sys/class/dmi/id/product_name"),
            sysfs.Read("sys/class/dmi/id/bios_version"),
            sysfs.Read("sys/class/dmi/id/bios_date"),
            sysfs.Read("proc/sys/kernel/osrelease"),
            mode?.Current,
            mode?.Choices ?? [],
            limits.Select(l => new LimitStatus(l.Name, l.DisplayName, l.Current,
                l.Range.IsKnown ? l.Range.Min : null,
                l.Range.IsKnown ? l.Range.Max : null,
                l.Range.IsKnown ? l.Range.Step : null,
                l.Range.DefaultValue)).ToArray(),
            power.ChargeType,
            power.ChargeTypes,
            power.Conservation,
            power.BatteryName is { } name ? new(name, power.Percent, power.BatteryStatus, power.Watts) : null,
            fans,
            power.AcOnline,
            openGpu is null ? null : Linux.Gpu.ReadStatus(sysfs, openGpu, unavailable),
            unavailable);
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public void Print(TextWriter output)
    {
        Line("Machine", Vendor is null && Model is null && ProductName is null ? "not reported" : $"{Vendor} {Model} ({ProductName ?? Unknown})");
        Line("BIOS", BiosVersion is null ? "not reported" : $"{BiosVersion} ({BiosDate ?? Unknown})");
        Line("Kernel", Kernel ?? Unknown);
        Line("Power mode", Why("powerMode") ?? $"{PowerMode ?? Unknown} (choices: {string.Join(", ", PowerModeChoices)})");

        Line("Power limits", Why("powerLimits") ?? (PowerMode == Linux.PowerMode.Custom ? "" : "read-only until the power mode is \"custom\""));
        foreach (var l in PowerLimits)
            output.WriteLine($"  {l.Name,-16} {Text(l.Current)} (min {Text(l.Min)}, max {Text(l.Max)}, step {Text(l.Step)}, default {Text(l.Default)})  {l.DisplayName}");

        Line("Charging", Why("charging") ?? (ChargeType is null ? "" : $"{ChargeType} (choices: {string.Join(", ", ChargeTypeChoices)}), ")
            + $"conservation {Conservation switch { true => "on", false => "off", null => Unknown }}");
        Line("Battery", Why("battery") ?? $"{Text(Battery!.Percent)}%, {Battery.State ?? Unknown}, "
            + (Battery.Watts is { } watts ? string.Create(CultureInfo.InvariantCulture, $"{watts:0.0} W") : "power draw not reported"));
        Line("AC adapter", Why("acOnline") ?? (AcOnline == true ? "connected" : "not connected"));
        Line("CPU voltage", "run \"sudo blackbook cpu-voltage\"");

        Line("Fans", Why("fans") ?? "");
        foreach (var f in Fans)
            output.WriteLine($"  {f.Name,-16} {Text(f.Rpm)} rpm ("
                + (f.Target switch { null => "no manual control", 0 => "automatic", { } target => $"set to {target}" })
                + $", min {Text(f.Min)}, max {Text(f.Max)})");

        Line("GPU", Why("gpu") ?? $"{Gpu!.Name ?? Unknown}, driver {Gpu.DriverVersion ?? Unknown}, "
            + (Gpu.Watts is { } draw ? string.Create(CultureInfo.InvariantCulture, $"{draw:0.0} W") : "power draw not reported")
            + (Gpu.LimitWatts is { } limit ? string.Create(CultureInfo.InvariantCulture, $" (limit {limit:0.0} W)") : ""));
        if (Gpu is { Asleep: false })
        {
            GpuLine("core offset", "gpuCore", OffsetText(Gpu.Core));
            GpuLine("memory offset", "gpuMemory", OffsetText(Gpu.Memory));
            GpuLine("max clock", "gpuMaxClock", Gpu.MaxClock is not { } cap ? null
                : (cap.LastSet is { } last ? $"last set to {last} MHz by blackbook, which the driver cannot confirm" : "not known; the driver cannot report it")
                + $" (min {cap.Choices[0]}, max {cap.Choices[^1]})");
        }

        string? Why(string key) => Unavailable.GetValueOrDefault(key);
        string Text(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? Unknown;
        string? OffsetText(OffsetStatus? o) => o is null ? null : $"{o.Offset} MHz (min {o.Min}, max {o.Max})";
        void GpuLine(string name, string key, string? value) => output.WriteLine($"  {name,-16} {value ?? Why(key)}");
        void Line(string name, string value) => output.WriteLine($"{name + ":",-14} {value}".TrimEnd());
    }
}

public sealed record LimitStatus(string Name, string? DisplayName, long? Current, int? Min, int? Max, int? Step, int? Default);

/// <param name="Watts">Rate at which the battery charges or discharges, depending on <paramref name="State"/>.</param>
public sealed record BatteryStatus(string Name, long? Percent, string? State, double? Watts);
