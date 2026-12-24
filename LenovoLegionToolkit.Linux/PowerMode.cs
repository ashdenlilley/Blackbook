using System;
using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Linux;

/// <summary>The platform profile: lenovo-wmi-gamezone's own device, or the older system-wide file.</summary>
public sealed class PowerMode
{
    public const string Custom = "custom";
    public const string Balanced = "balanced";
    public const string Unavailable = "not exposed by this kernel (needs the lenovo-wmi-gamezone driver, Linux 6.17 or newer)";

    internal const string LegacyPath = "sys/firmware/acpi/platform_profile";

    private readonly Sysfs _sysfs;

    public string Path { get; }
    public IReadOnlyList<string> Choices { get; }
    public string? Current => _sysfs.Read(Path);

    private PowerMode(Sysfs sysfs, string path, string? choices)
    {
        _sysfs = sysfs;
        Path = path;
        Choices = choices?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
    }

    public static PowerMode? Find(Sysfs sysfs)
    {
        var devices = sysfs.Directories("sys/class/platform-profile");
        var device = devices.FirstOrDefault(d => sysfs.Read($"{d}/name") == "lenovo-wmi-gamezone")
                     ?? (devices.Count == 1 ? devices[0] : null);
        if (device is not null)
            return new(sysfs, $"{device}/profile", sysfs.Read($"{device}/choices"));

        if (!sysfs.Exists(LegacyPath))
            return null;

        // The system-wide file only ever reports "custom"; the kernel rejects writing it there.
        return new(sysfs, LegacyPath, sysfs.Read($"{LegacyPath}_choices")?.Replace(Custom, ""));
    }

    public Change Set(string mode)
    {
        if (!Choices.Contains(mode))
            throw new CommandException($"Power mode \"{mode}\" is not offered. Choices: {string.Join(", ", Choices)}.");

        var previous = Current ?? throw new CommandException("The current power mode cannot be read, so it could not be restored. Nothing was changed.");
        return new("power mode", Path, previous, mode, () => Current);
    }
}
