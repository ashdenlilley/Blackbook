using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LenovoLegionToolkit.Linux;

/// <param name="User">The name, or "uid 1000" when the system does not list one.</param>
/// <param name="Access">The device files it has open, such as "nvidia0" and "renderD129".</param>
public sealed record GpuUser(int Pid, string Name, string User, IReadOnlyList<string> Access)
{
    [JsonIgnore]
    public string AccessText => string.Join(", ", Access.Select(a =>
        a.StartsWith("card") ? $"display ({a})" : a.StartsWith("renderD") ? $"rendering ({a})" : $"NVIDIA driver ({a})"));
}

/// <summary>
/// Which programs have the NVIDIA GPU open. Everything comes from /proc links and files that the kernel answers from memory.
/// Opening a device file would wake the GPU, and so does reading /proc/driver/nvidia/gpus/*/information.
/// </summary>
/// <param name="RuntimeStatus">The kernel's word, such as "active" or "suspended".</param>
/// <param name="Control">"on" when Linux may never let the GPU sleep, "auto" when it may.</param>
/// <param name="DynamicPowerManagement">The driver option of that name; 0 means that the driver never lets the GPU sleep.</param>
/// <param name="Displays">Connected displays on ports of this GPU.</param>
/// <param name="HelpersOnly">Programs that have only files such as nvidiactl open, which do not hold the GPU awake by themselves.</param>
/// <param name="Unchecked">Processes whose open files this user may not see.</param>
/// <param name="OthersHidden">Whether /proc does not even list the processes of other users.</param>
public sealed partial record GpuUsers(
    string Address,
    string? RuntimeStatus,
    string? Control,
    long? AwakeMilliseconds,
    long? AsleepMilliseconds,
    long? DynamicPowerManagement,
    IReadOnlyList<string> Displays,
    IReadOnlyList<GpuUser> Users,
    IReadOnlyList<GpuUser> HelpersOnly,
    int Unchecked,
    bool OthersHidden)
{
    private const long KernelThread = 0x00200000; // PF_KTHREAD

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Null when the kernel does not say.</summary>
    public bool? Asleep => RuntimeStatus switch { "suspended" or "suspending" => true, "active" or "resuming" => false, _ => null };

    public bool Complete => Unchecked == 0 && !OthersHidden;

    public string Conclusion
    {
        get
        {
            var programs = Users.Count == 1 ? "1 program has" : $"{Users.Count} programs have";
            return (Asleep, Users.Count) switch
            {
                (true, 0) => "The GPU is asleep now.",
                (true, _) => $"The GPU is asleep now, although {programs} it open.",
                (false, 0) => "The GPU is awake, but no program was found that has it open.",
                (false, _) => $"The GPU is awake, and {programs} it open.",
                (null, 0) => "The kernel does not say whether the GPU sleeps. No program was found that has it open.",
                (null, _) => $"The kernel does not say whether the GPU sleeps. {programs} it open."
            };
        }
    }

    /// <summary>Only what was read; guesses belong in <see cref="Possible"/>.</summary>
    public IReadOnlyList<string> Findings => new[]
    {
        Control == "on" ? "Linux may never let the GPU sleep: its power/control is \"on\". See \"GPU never sleeps\" in docs/linux.md." : null,
        DynamicPowerManagement == 0 ? "The NVIDIA driver never lets the GPU sleep: its option NVreg_DynamicPowerManagement is 0." : null,
        Displays.Count > 0 ? $"A display is connected to a port of this GPU: {string.Join(", ", Displays)}." : null
    }.OfType<string>().ToArray();

    /// <summary>What may keep the GPU awake but was not established, or null.</summary>
    public string? Possible => Asleep != false || Users.Count > 0 ? null
        : "Possible reasons that were not checked: "
            + (Complete ? "" : "a program that could not be checked, ")
            + "a program that stopped only seconds ago, or another setting of the NVIDIA driver.";

    public string? Incomplete => OthersHidden ? "This system hides the programs of other users, so the list may be incomplete. Run \"sudo blackbook gpu users\" to see all."
        : Unchecked > 0 ? $"{Unchecked} {(Unchecked == 1 ? "process" : "processes")} could not be checked, so the list may be incomplete. Run \"sudo blackbook gpu users\" to see all."
        : null;

    public static int Run(bool json, Sysfs sysfs, TextWriter output)
    {
        var users = Read(sysfs);
        if (json)
            output.WriteLine(JsonSerializer.Serialize(users, JsonOptions));
        else
            users.Print(output);
        return 0;
    }

    public static GpuUsers Read(Sysfs sysfs)
    {
        var address = Gpu.FindAll(sysfs) switch
        {
            [] => throw new CommandException($"Cannot list GPU users: {Gpu.None}."),
            [var only] => only,
            // The file that tells which /dev/nvidia<N> belongs to which card wakes the card.
            _ => throw new CommandException("Cannot list GPU users: there is more than one NVIDIA GPU, and telling them apart would wake them.")
        };

        var device = $"sys/bus/pci/devices/{address}";
        var nodes = sysfs.Directories($"{device}/drm").Select(d => Path.GetFileName(d)!).Where(n => DrmNode().IsMatch(n)).ToHashSet();

        var users = new List<GpuUser>();
        var helpers = new List<GpuUser>();
        var skipped = 0;
        var names = UserNames(sysfs);
        foreach (var process in sysfs.Directories("proc"))
        {
            if (!int.TryParse(process["proc/".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || HasNoFiles(sysfs, process))
                continue;

            if (sysfs.OpenFiles(process) is not { } files)
            {
                // It may have ended in the meantime, and then there is nothing left to check.
                if (sysfs.DirectoryExists(process))
                    skipped++;
                continue;
            }

            var opened = files.Where(f => f.StartsWith("/dev/")).Select(f => f["/dev/".Length..]).Distinct().Order(StringComparer.Ordinal).ToArray();
            var gpu = opened.Where(f => NvidiaNode().IsMatch(f) || (f.StartsWith("dri/") && nodes.Contains(f["dri/".Length..]))).Select(f => f.Split('/')[^1]).ToArray();
            var shared = opened.Where(f => f.StartsWith("nvidia")).ToArray();
            if (gpu.Length > 0)
                users.Add(User(gpu));
            else if (shared.Length > 0)
                helpers.Add(User(shared));

            GpuUser User(string[] access)
            {
                // Programs choose their own name, and this may be printed in the terminal of root.
                var name = new string((sysfs.Read($"{process}/comm") ?? "").Select(c => char.IsControl(c) ? '?' : c).ToArray());
                // "Uid:" is followed by the real and the effective user.
                var uid = sysfs.Read($"{process}/status")?.Split('\n').FirstOrDefault(l => l.StartsWith("Uid:"))?.Split('\t', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(2);
                return new(pid, name.Length > 0 ? name : "unknown", uid is null ? "unknown" : names.GetValueOrDefault(uid, $"uid {uid}"), access);
            }
        }

        return new(
            address,
            sysfs.Read($"{device}/power/runtime_status"),
            sysfs.Read($"{device}/power/control"),
            sysfs.ReadNumber($"{device}/power/runtime_active_time"),
            sysfs.ReadNumber($"{device}/power/runtime_suspended_time"),
            DriverOption(sysfs),
            Connected(sysfs, device, nodes),
            users.OrderBy(u => u.Pid).ToArray(),
            helpers.OrderBy(u => u.Pid).ToArray(),
            skipped,
            !sysfs.DirectoryExists("proc/1"));
    }

    private void Print(TextWriter output)
    {
        output.WriteLine(Conclusion);
        foreach (var finding in Findings)
            output.WriteLine(finding);
        if (Possible is { } possible)
            output.WriteLine(possible);

        output.WriteLine();
        output.WriteLine($"GPU:           {Address}, {RuntimeStatus ?? "state not reported"}");
        output.WriteLine($"Power control: {Control switch { "auto" => "auto (Linux may let it sleep)", "on" => "on (Linux may never let it sleep)", _ => Control ?? "not reported" }}");
        if (AwakeMilliseconds is { } awake && AsleepMilliseconds is { } asleep)
            output.WriteLine($"Since start:   awake {Text(awake)}, asleep {Text(asleep)}");

        if (Users.Count > 0)
        {
            output.WriteLine();
            var width = Math.Max(8, Users.Max(u => u.User.Length));
            output.WriteLine($"{"PID",7}  {"User".PadRight(width)}  {"Program",-15}  Access");
            foreach (var u in Users)
                output.WriteLine($"{u.Pid,7}  {u.User.PadRight(width)}  {u.Name,-15}  {u.AccessText}");
        }

        if (HelpersOnly.Count > 0)
        {
            output.WriteLine();
            output.WriteLine($"Only control files of the driver open, which do not keep the GPU awake by themselves: {string.Join(", ", HelpersOnly.Select(u => $"{u.Name} ({u.Pid})"))}");
        }

        if (Incomplete is { } incomplete)
        {
            output.WriteLine();
            output.WriteLine(incomplete);
        }

        static string Text(long milliseconds)
        {
            var time = TimeSpan.FromMilliseconds(milliseconds);
            return time.TotalMinutes < 1 ? $"{time.Seconds} s" : time.TotalHours < 1 ? $"{time.Minutes} min" : $"{(long)time.TotalHours} h {time.Minutes} min";
        }
    }

    /// <summary>Kernel threads and ended processes: nobody but root may look, although there is nothing to see.</summary>
    private static bool HasNoFiles(Sysfs sysfs, string process)
    {
        // "pid (name) state ppid pgrp session tty tpgid flags ..."; the name may contain spaces and brackets.
        if (sysfs.Read($"{process}/stat") is not { } stat || stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries) is not { Length: > 6 } fields)
            return false;
        return fields[0] is "Z" or "X" || (long.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out var flags) && (flags & KernelThread) != 0);
    }

    private static Dictionary<string, string> UserNames(Sysfs sysfs)
    {
        var names = new Dictionary<string, string>();
        foreach (var fields in (sysfs.Read("etc/passwd") ?? "").Split('\n').Select(l => l.Split(':')).Where(f => f.Length > 2))
            names.TryAdd(fields[2], fields[0]);
        return names;
    }

    private static long? DriverOption(Sysfs sysfs) =>
        sysfs.Read("proc/driver/nvidia/params")?.Split('\n').Select(l => l.Split(": ")).FirstOrDefault(p => p is ["DynamicPowerManagement", _]) is [_, var value]
        && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>Reading "status" shows what the driver saw last; only writing to it asks the port.</summary>
    private static IReadOnlyList<string> Connected(Sysfs sysfs, string device, IEnumerable<string> nodes) => nodes
        .Where(n => n.StartsWith("card"))
        .SelectMany(card => sysfs.Directories($"{device}/drm/{card}")
            .Where(c => Path.GetFileName(c).StartsWith($"{card}-") && sysfs.Read($"{c}/status") == "connected")
            .Select(c => Path.GetFileName(c)[(card.Length + 1)..]))
        .Order(StringComparer.Ordinal)
        .ToArray();

    // nvidiactl, nvidia-uvm and nvidia-modeset belong to the driver, not to one GPU.
    [GeneratedRegex("^nvidia[0-9]+$")]
    private static partial Regex NvidiaNode();

    [GeneratedRegex("^(card|renderD)[0-9]+$")]
    private static partial Regex DrmNode();
}

public partial class Sysfs
{
    /// <summary>What the open files of a process point to, or null when this user may not see them or the process has ended.</summary>
    public virtual IReadOnlyList<string>? OpenFiles(string process)
    {
        try
        {
            // The links are only read, never followed, and may vanish one by one.
            return Directory.EnumerateFileSystemEntries(FullPath($"{process}/fd")).Select(LinkTarget).OfType<string>().ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        static string? LinkTarget(string link)
        {
            try
            {
                return new FileInfo(link).LinkTarget;
            }
            catch (IOException)
            {
                return null;
            }
        }
    }
}
