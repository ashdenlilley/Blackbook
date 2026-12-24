using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace LenovoLegionToolkit.Linux;

public enum CheckState
{
    Ok,
    Missing,
    NotNeeded
}

/// <param name="Core">Whether power modes, limits or charging depend on it.</param>
public sealed record Check(string Name, CheckState State, string Advice, bool Core = false)
{
    public string StateText => State switch { CheckState.Ok => "ok", CheckState.Missing => "missing", _ => "not needed" };
}

/// <summary>Looks at what the laptop needs for each feature. It changes nothing and never wakes the GPU.</summary>
public static partial class Doctor
{
    private const string SecureBootVariable = "sys/firmware/efi/efivars/SecureBoot-8be4df61-93ca-11d2-aa0d-00e098032b8c";
    private const string NvidiaVendor = "0x10de";

    private static readonly Version OldestKernel = new(6, 17);
    private static readonly Version BetterKernel = new(6, 19);

    /// <param name="canLoad">Whether the system finds a shared library; tests replace it.</param>
    public static int Run(Sysfs sysfs, TextWriter output, Func<string, bool>? canLoad = null)
    {
        var checks = Read(sysfs, canLoad);
        foreach (var check in checks)
            output.WriteLine($"{check.StateText,-11} {check.Name,-22} {check.Advice}");

        var works = CoreWorks(checks);
        output.WriteLine();
        output.WriteLine(works
            ? "Power modes, power limits and charging can be used."
            : "Power modes, power limits or charging cannot be used yet; see the lines marked missing.");
        return works ? 0 : 1;
    }

    public static bool CoreWorks(IEnumerable<Check> checks) => checks.All(c => !c.Core || c.State == CheckState.Ok);

    public static IReadOnlyList<Check> Read(Sysfs sysfs, Func<string, bool>? canLoad = null)
    {
        var release = sysfs.Read("proc/sys/kernel/osrelease");
        var power = new Power(sysfs);
        return
        [
            Kernel(release),
            // What the driver exposes counts, because a loaded driver may still find no matching firmware.
            Driver(sysfs, release, "Power modes", "lenovo_wmi_gamezone", "CONFIG_LENOVO_WMI_GAMEZONE", "Linux 6.17 or newer",
                sysfs.Directories("sys/class/platform-profile").Any(d => sysfs.Read($"{d}/name") == "lenovo-wmi-gamezone")),
            Driver(sysfs, release, "Power limits", "lenovo_wmi_other", "CONFIG_LENOVO_WMI_TUNING", "Linux 6.17 or newer",
                PowerLimit.FindAll(sysfs).Count > 0),
            Driver(sysfs, release, "Charging", "ideapad_laptop", "CONFIG_IDEAPAD_LAPTOP", "Linux 4.14 or newer",
                power.ChargeTypes.Count > 0 || power.Conservation is not null),
            Nvidia(sysfs, canLoad ?? CanLoad),
            Lockdown(sysfs),
            Msr(sysfs, release),
            Pkexec(sysfs),
            BackgroundService(sysfs),
            ProfileDaemon(sysfs)
        ];
    }

    private static Check Kernel(string? release)
    {
        const string name = "Kernel";
        if (release is null || VersionPattern().Match(release) is not { Success: true } match || !Version.TryParse(match.Value, out var version))
            return new(name, CheckState.Missing, $"The kernel version ({release ?? "not reported"}) cannot be read; Linux 6.17 or newer is needed.", Core: true);
        if (version < OldestKernel)
            return new(name, CheckState.Missing, $"Linux {release} is too old; install 6.17 or newer, better 6.19 or newer.", Core: true);
        return new(name, CheckState.Ok, version < BetterKernel
            ? $"Linux {release} works, but 6.19 or newer is better: it names the power modes correctly."
            : $"Linux {release} is new enough.", Core: true);
    }

    private static Check Driver(Sysfs sysfs, string? release, string feature, string module, string option, string kernel, bool exposed)
    {
        var (state, advice) = exposed ? (CheckState.Ok, $"The {module} driver works.")
            : sysfs.DirectoryExists($"sys/module/{module}") || Ships(sysfs, release, module, "builtin") ? (CheckState.Missing, $"The {module} driver is loaded but offers nothing on this laptop; check for a BIOS update and run \"journalctl -k -g lenovo\".")
            : Ships(sysfs, release, module, "dep") ? (CheckState.Missing, $"This kernel has the {module} driver but did not load it; run \"sudo modprobe {module}\".")
            : (CheckState.Missing, $"No {module} driver was found for this kernel; use {kernel}, built with {option}.");
        return new(feature, state, advice, Core: true);
    }

    private static Check Nvidia(Sysfs sysfs, Func<string, bool> canLoad)
    {
        const string name = "NVIDIA driver";
        if (sysfs.DirectoryExists("sys/module/nouveau"))
            return new(name, CheckState.Missing, "The nouveau driver is in use and cannot tune the GPU; install NVIDIA's own driver and restart (on Ubuntu \"sudo ubuntu-drivers install\").");
        if (sysfs.DirectoryExists("sys/module/nvidia"))
        {
            return canLoad("libnvidia-ml.so.1")
                ? new(name, CheckState.Ok, $"Version {sysfs.Read("sys/module/nvidia/version") ?? "unknown"} is loaded.")
                : new(name, CheckState.Missing, "The driver is loaded but libnvidia-ml.so.1 is not installed; install the NVIDIA compute libraries that match it.");
        }

        return sysfs.Directories("sys/bus/pci/devices").Any(d => sysfs.Read($"{d}/vendor") == NvidiaVendor)
            ? new(name, CheckState.Missing, "Install NVIDIA's own driver to tune the GPU, then restart (on Ubuntu \"sudo ubuntu-drivers install\").")
            : new(name, CheckState.NotNeeded, "No NVIDIA GPU is visible; if the laptop has one, check that the graphics mode in the BIOS does not turn it off.");
    }

    private static Check Lockdown(Sysfs sysfs)
    {
        const string name = "Kernel lockdown";
        // The kernel marks the active level: "none [integrity] confidentiality".
        var level = sysfs.Read("sys/kernel/security/lockdown")?.Split(' ').FirstOrDefault(l => l.StartsWith('['))?.Trim('[', ']');
        var secureBoot = sysfs.Read(SecureBootVariable) is { Length: > 0 } variable ? variable[^1] == '\u0001' : (bool?)null;
        var how = secureBoot == false ? "remove \"lockdown=\" from the kernel command line" : "turn off Secure Boot in the BIOS";
        return level switch
        {
            "none" => new(name, CheckState.Ok, "It is off, so it does not block CPU voltage changes."),
            not null => new(name, CheckState.Missing, $"Lockdown ({level}) blocks CPU voltage changes; {how} only if you want them."),
            null when secureBoot == true => new(name, CheckState.Missing, "Secure Boot is on, which usually blocks CPU voltage changes; turn it off in the BIOS only if you want them."),
            null => new(name, CheckState.Ok, "The kernel reports no lockdown and Secure Boot is not on.")
        };
    }

    private static Check Msr(Sysfs sysfs, string? release)
    {
        const string name = "CPU registers (msr)";
        if (sysfs.Exists("dev/cpu/0/msr") || sysfs.DirectoryExists("sys/module/msr"))
            return new(name, CheckState.Ok, "The msr module is loaded.");
        return new(name, CheckState.Missing, Ships(sysfs, release, "msr", "dep")
            ? "Needed only for CPU voltage changes; run \"sudo modprobe msr\"."
            : "Needed only for CPU voltage changes, but it was not found for this kernel; use one built with CONFIG_X86_MSR.");
    }

    private static Check Pkexec(Sysfs sysfs) =>
        new[] { "usr/bin/pkexec", "usr/local/bin/pkexec", "run/wrappers/bin/pkexec" }.Any(sysfs.Exists)
            ? new("pkexec", CheckState.Ok, "The window can ask for your password to change a setting.")
            : new("pkexec", CheckState.Missing, "The window cannot change settings without it; install it with \"sudo apt install pkexec\" (Fedora and Arch: the polkit package) or use sudo in a terminal.");

    private static Check BackgroundService(Sysfs sysfs)
    {
        var state = ServiceState.Read(sysfs);
        var ok = state is { Running: true, Enabled: true };
        return new("Background service", ok ? CheckState.Ok : CheckState.Missing,
            string.Join(' ', state.Problems.Prepend(ok ? "It runs, and starts at each boot." : "Automatic modes and saved tuning need it.")));
    }

    /// <summary>Running programs that may change the power mode as well.</summary>
    public static IReadOnlyList<string> PowerTools(Sysfs sysfs) =>
        sysfs.Directories("proc")
            .Where(d => char.IsAsciiDigit(d["proc/".Length]))
            .Select(d => PowerTool(sysfs, d))
            .OfType<string>().Distinct().ToArray();

    // The kernel cuts process names off after 15 characters.
    internal static string? PowerTool(Sysfs sysfs, string process) =>
        sysfs.Read($"{process}/comm") switch { "power-profiles-" => "power-profiles-daemon", "tuned" or "tuned-ppd" => "TuneD", _ => null };

    private static Check ProfileDaemon(Sysfs sysfs)
    {
        const string name = "Other power tools";
        var running = PowerTools(sysfs);
        return running.Count == 0
            ? new(name, CheckState.NotNeeded, "Neither power-profiles-daemon nor TuneD is running, so nothing else changes the power mode.")
            : new(name, CheckState.Ok, $"{string.Join(" and ", running)} is running and may change the power mode as well; choose the mode in one place only."
                + (sysfs.Exists(AutoMode.ConfigFile) ? " Blackbook's automatic modes are on too: leave the power profile unchanged in the power management settings of the desktop." : ""));
    }

    /// <summary>Whether the running kernel comes with the module, as a file ("dep") or built in ("builtin").</summary>
    private static bool Ships(Sysfs sysfs, string? release, string module, string list) =>
        release is not null
        && sysfs.Read($"lib/modules/{release}/modules.{list}") is { } modules
        // File names use either sign, and may be compressed: "kernel/drivers/.../lenovo-wmi-other.ko.zst: ...".
        && modules.Split('\n').Any(l => l.Split(':')[0].Split('/')[^1].Split('.')[0].Replace('-', '_') == module);

    private static bool CanLoad(string library)
    {
        if (!NativeLibrary.TryLoad(library, out var handle))
            return false;
        NativeLibrary.Free(handle);
        return true;
    }

    [GeneratedRegex(@"^\d+\.\d+")]
    private static partial Regex VersionPattern();
}
