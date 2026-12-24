using System.Linq;

namespace LenovoLegionToolkit.Linux;

/// <summary>The package sensor of an Intel CPU. It never touches the NVIDIA GPU, which a reading would wake.</summary>
public sealed class CpuTemperature(Sysfs sysfs)
{
    public const string Unavailable = "The kernel does not show a CPU package sensor (needs the coretemp driver).";

    // The kernel documents that the package, if it is there, is always temp1.
    private readonly string? _path = sysfs.Directories("sys/class/hwmon")
        .Where(d => sysfs.Read($"{d}/name") == "coretemp" && sysfs.Read($"{d}/temp1_label")?.StartsWith("Package id") == true)
        .Select(d => $"{d}/temp1_input")
        .FirstOrDefault();

    public bool IsAvailable => _path is not null;

    public double? Celsius => _path is not null && sysfs.ReadNumber(_path) is { } millidegrees ? millidegrees / 1000.0 : null;
}
