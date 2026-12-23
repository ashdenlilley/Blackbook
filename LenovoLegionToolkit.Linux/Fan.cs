using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Linux;

/// <summary>
/// One fan of the lenovo-wmi-other driver. Read only on purpose: on some Legions the firmware does not take the fans
/// back after a manual speed, not even after a restart.
/// </summary>
/// <param name="Target">The requested speed; 0 is automatic. Null when the firmware offers no control.</param>
public sealed record Fan(string Name, long? Rpm, long? Target, long? Min, long? Max)
{
    public const string Unavailable = "not exposed by this kernel (needs the lenovo-wmi-other driver, Linux 7.0 or newer, and firmware support)";

    private const int MaxFans = 8;

    public static IReadOnlyList<Fan> FindAll(Sysfs sysfs) =>
        sysfs.Directories("sys/class/hwmon")
            .Where(d => sysfs.Read($"{d}/name") == "lenovo_wmi_other")
            .SelectMany(d => Enumerable.Range(1, MaxFans).Select(n => (Path: $"{d}/fan{n}", Number: n)))
            .Where(f => sysfs.Exists($"{f.Path}_input"))
            .Select(f => new Fan(
                sysfs.Read($"{f.Path}_label") ?? $"Fan {f.Number}",
                sysfs.ReadNumber($"{f.Path}_input"),
                sysfs.ReadNumber($"{f.Path}_target"),
                sysfs.ReadNumber($"{f.Path}_min"),
                sysfs.ReadNumber($"{f.Path}_max")))
            .ToArray();
}
