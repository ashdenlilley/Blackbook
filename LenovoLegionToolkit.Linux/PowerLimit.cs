using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Linux;

/// <summary>A power or temperature limit among the firmware attributes of the lenovo-wmi-other driver.</summary>
public sealed record PowerLimit(string Name, string Path, string? DisplayName, long? Current, TuningRange Range)
{
    public const string Unavailable = "not exposed by this kernel (needs the lenovo-wmi-other driver, Linux 6.17 or newer, and firmware support)";

    // Left out on purpose: dgpu_enable, which can take the GPU away from the running system, and gpu_mode.
    private static readonly string[] OtherLimits = ["cpu_temp", "gpu_temp", "gpu_nv_ac_offset", "gpu_nv_bpl", "gpu_nv_cpu_boost", "gpu_nv_ctgp", "gpu_nv_ppab"];

    private static bool IsLimit(string name) => name.StartsWith("ppt_") || OtherLimits.Contains(name);

    public static IReadOnlyList<PowerLimit> FindAll(Sysfs sysfs) =>
        sysfs.Directories("sys/class/firmware-attributes")
            .Where(d => System.IO.Path.GetFileName(d).StartsWith("lenovo-wmi-other"))
            .SelectMany(d => sysfs.Directories($"{d}/attributes"))
            .Where(d => IsLimit(System.IO.Path.GetFileName(d)) && sysfs.Read($"{d}/type") == "integer")
            .Select(d => new PowerLimit(
                System.IO.Path.GetFileName(d),
                $"{d}/current_value",
                sysfs.Read($"{d}/display_name"),
                sysfs.ReadNumber($"{d}/current_value"),
                ReadRange(sysfs, d)))
            .ToArray();

    /// <summary>Returns why the value cannot be written, or null when it can.</summary>
    public string? Refusal(int value) => Range.Check(value) switch
    {
        TuningCheck.UnknownRange => $"{Name}: the firmware does not report a usable range",
        TuningCheck.OffStep => $"{Name}: {value} does not match the firmware step ({Range})",
        // TuningRange accepts a firmware default outside the range, but the kernel driver rejects it.
        TuningCheck.Valid when value >= Range.Min && value <= Range.Max => null,
        _ => $"{Name}: {value} is outside the range the firmware reports ({Range})"
    };

    public Change Set(Sysfs sysfs, int value)
    {
        if (Current is not { } previous)
            throw new CommandException($"{Name}: the current value cannot be read, so it could not be restored. Nothing was changed.");

        return new(Name, Path, Text(previous), Text(value), () => sysfs.Read(Path));
    }

    private static TuningRange ReadRange(Sysfs sysfs, string directory)
    {
        var defaultValue = ReadInt("default_value");
        return ReadInt("min_value") is { } min && ReadInt("max_value") is { } max && ReadInt("scalar_increment") is { } step
            ? new(min, max, step, [], defaultValue)
            : new(0, 0, 0, [], defaultValue);

        int? ReadInt(string file) => sysfs.ReadNumber($"{directory}/{file}") is { } n and >= int.MinValue and <= int.MaxValue ? (int)n : null;
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
}
