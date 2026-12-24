using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Linux;

/// <summary>Voltage offsets of the i9-13900HX. Nothing is saved; a restart brings back what the BIOS sets.</summary>
public static class CpuVoltage
{
    public const int Lowest = -100;
    public const int MaxStep = 30;

    // Cores and cache share one supply, which follows the higher request, so both need the same offset.
    private static readonly Plane[] Planes = [new("core", 0), new("cache", 2)];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record Plane(string Name, int Index);

    private sealed record Change(Plane Plane, VoltageSetting Previous, VoltageSetting Value);

    /// <summary>Returns null on wrong usage.</summary>
    public static int? Run(string[] options, bool dryRun, Sysfs sysfs, TextReader input, TextWriter output, TimeProvider? time, CancellationToken stop)
    {
        switch (options)
        {
            case []:
                Print(Read(sysfs, out _), output);
                return 0;
            case ["--json"]:
                output.WriteLine(JsonSerializer.Serialize(Read(sysfs, out _), JsonOptions));
                return 0;
            case ["reset"]:
                return Set(0, dryRun, sysfs, input, output, time, stop);
            case [var text] when int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var millivolts):
                return Set(millivolts, dryRun, sysfs, input, output, time, stop);
            default:
                return null;
        }
    }

    private static int Set(int target, bool dryRun, Sysfs sysfs, TextReader input, TextWriter output, TimeProvider? time, CancellationToken stop)
    {
        if (target > 0)
            throw new CommandException("Only negative offsets are allowed; a higher voltage could damage the CPU. Nothing was changed.");
        if (target < Lowest)
            throw new CommandException($"{target} mV is below the limit of {Lowest} mV. Nothing was changed.");

        var state = Read(sysfs, out var settings);
        if (state.Problems.Count > 0)
            throw new CommandException(string.Join(Environment.NewLine, state.Problems.Append("Nothing was changed.")));

        var all = Planes.Zip(settings, (plane, previous) => new Change(plane, previous, previous.WithOffset(target))).ToArray();
        if (all.FirstOrDefault(c => target < c.Previous.Millivolts - MaxStep) is { } tooFar)
            throw new CommandException($"{target} mV is more than {MaxStep} mV below the current {tooFar.Plane.Name} offset of {tooFar.Previous}. Lower it in smaller steps and test each one. Nothing was changed.");

        var changes = all.Where(c => c.Value != c.Previous).ToArray();
        if (changes.Length == 0)
        {
            output.WriteLine("Already set; nothing to change.");
            return 0;
        }

        foreach (var change in changes)
            output.WriteLine($"{(dryRun ? "Would set" : "Setting")} {change.Plane.Name}: {change.Previous} -> {change.Value}");
        if (dryRun)
            return 0;

        var mailbox = new VoltageMailbox(sysfs.Msr);

        // Going back up to 0 is safe, but a BIOS may also have raised the voltage.
        if (target == 0 && changes.All(c => c.Previous.Millivolts < 0))
        {
            Apply(mailbox, changes);
            output.WriteLine("The CPU voltage offsets are 0.");
            return 0;
        }

        return Trial.Run(TuningKind.CpuVoltage, () => Apply(mailbox, changes), () => Undo(mailbox, changes), input, output, time, stop) ? 0 : 1;
    }

    /// <summary>Returns the offset that is active on core and cache, or throws why there is none to save.</summary>
    public static int ReadForSaving(Sysfs sysfs)
    {
        var state = Read(sysfs, out _);
        if (state.Problems.Count > 0)
            throw new CommandException(string.Join(Environment.NewLine, state.Problems));
        if (state.CoreMillivolts != state.CacheMillivolts)
            throw new CommandException("The core and the cache have different offsets. Set one with \"blackbook cpu-voltage\" first.");
        return state.CoreMillivolts is < 0 and >= Lowest and var offset
            ? offset
            : throw new CommandException($"The offset is {state.CoreMillivolts} mV, and only {Lowest} to -1 mV can be saved.");
    }

    /// <summary>Sets a saved offset without a trial, but with the same checks and in the same small steps.</summary>
    /// <param name="beforeWrite">Runs once before the first write, and not at all when the offset is already active.</param>
    /// <returns>Whether anything was written.</returns>
    public static bool Load(int target, Sysfs sysfs, Action beforeWrite)
    {
        if (target is >= 0 or < Lowest)
            throw new CommandException($"{target} mV is not between {Lowest} and -1 mV");

        var state = Read(sysfs, out var settings);
        if (state.Problems.Count > 0)
            throw new CommandException(string.Join(' ', state.Problems));

        var mailbox = new VoltageMailbox(sysfs.Msr);
        var original = Planes.Zip(settings, (plane, previous) => new Change(plane, previous, previous.WithOffset(target))).ToArray();
        if (original.All(c => c.Value == c.Previous))
            return false;

        beforeWrite();
        try
        {
            while (true)
            {
                var step = Planes.Zip(settings, (plane, previous) => new Change(plane, previous, previous.WithOffset(Math.Max(target, previous.Millivolts - MaxStep))))
                    .Where(c => c.Value != c.Previous).ToArray();
                if (step.Length == 0)
                    return true;
                Apply(mailbox, step);
                settings = Planes.Select(p => mailbox.Read(p.Index)).ToArray();
            }
        }
        catch (Exception e) when (e is CommandException or IOException)
        {
            // A step that failed was undone; the steps before it were not.
            throw new CommandException($"{e.Message} {Restore(mailbox, original) ?? "The offsets from before are active."}");
        }
    }

    private static void Apply(VoltageMailbox mailbox, IReadOnlyList<Change> changes)
    {
        var attempted = new Stack<Change>();
        foreach (var change in changes)
        {
            attempted.Push(change);
            var error = TryWrite(mailbox, change.Plane, change.Value);
            if (error is null && attempted.FirstOrDefault(c => TryRead(mailbox, c.Plane) != c.Value) is { } wrong)
                error = $"the {wrong.Plane.Name} offset reads back as {Text(TryRead(mailbox, wrong.Plane))} instead of {wrong.Value}";

            if (error is not null)
                throw new CommandException($"The CPU did not accept {change.Value} for the {change.Plane.Name}, so its voltage is probably locked by the BIOS ({error}). "
                    + (Restore(mailbox, attempted) ?? "The previous offsets were restored."));
        }
    }

    private static void Undo(VoltageMailbox mailbox, IEnumerable<Change> changes)
    {
        if (Restore(mailbox, changes.Reverse().ToArray()) is { } failure)
            throw new CommandException(failure);
    }

    /// <summary>Returns null once every offset reads back as before.</summary>
    private static string? Restore(VoltageMailbox mailbox, IReadOnlyCollection<Change> changes)
    {
        foreach (var change in changes)
            TryWrite(mailbox, change.Plane, change.Previous);

        var failed = changes.Where(c => TryRead(mailbox, c.Plane) != c.Previous).ToArray();
        return failed.Length == 0
            ? null
            : "COULD NOT RESTORE " + string.Join(", ", failed.Select(c => $"{c.Plane.Name} (was {c.Previous}, now {Text(TryRead(mailbox, c.Plane))})")) + ". Restart the laptop to clear it.";
    }

    private static string? TryWrite(VoltageMailbox mailbox, Plane plane, VoltageSetting setting)
    {
        try
        {
            mailbox.Write(plane.Index, setting);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message.TrimEnd('.');
        }
    }

    private static VoltageSetting? TryRead(VoltageMailbox mailbox, Plane plane)
    {
        try
        {
            return mailbox.Read(plane.Index);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Text(VoltageSetting? setting) => setting?.ToString() ?? "unreadable";

    /// <param name="settings">One per plane, unless there are problems.</param>
    private static CpuVoltageState Read(Sysfs sysfs, out VoltageSetting[] settings)
    {
        settings = [];
        var problems = new List<string>();
        var state = new CpuVoltageState(CpuInfo(sysfs, "model name"), null, null, null, null, null, null, Lowest, MaxStep, problems);

        // The mailbox commands differ between CPU models. 183 is Raptor Lake HX and its desktop twin.
        if (CpuInfo(sysfs, "vendor_id") != "GenuineIntel" || CpuInfo(sysfs, "cpu family") != "6" || CpuInfo(sysfs, "model") != "183")
        {
            problems.Add("This only works on the Core i9-13900HX (Intel family 6, model 183), which this CPU is not.");
            return state;
        }

        var msr = sysfs.Msr;
        if (!msr.Exists)
        {
            problems.Add("The msr kernel module is not loaded. Run \"sudo modprobe msr\" and try again.");
            return state;
        }

        state = state with
        {
            OverclockingLock = Bit(ReadRegister(msr, 0x194), 20),
            // The first register says whether the CPU has the second one.
            UndervoltProtection = Bit(ReadRegister(msr, 0x10A), 23) == true ? Bit(ReadRegister(msr, 0x195), 1) : null,
            KernelLockdown = sysfs.Read("sys/kernel/security/lockdown")?.Split(' ').FirstOrDefault(m => m.StartsWith('['))?.Trim('[', ']'),
            RegisterWrites = sysfs.Read("sys/module/msr/parameters/allow_writes")
        };

        if (state.OverclockingLock == true)
            problems.Add("The BIOS has set the overclocking lock, so the CPU voltage cannot be changed.");
        if (state.UndervoltProtection == true)
            problems.Add("Undervolt protection is on in the BIOS, so the CPU voltage cannot be lowered.");

        var blocked = problems.Count;
        if (state.KernelLockdown is not (null or "none"))
            problems.Add($"Kernel lockdown ({state.KernelLockdown}) blocks access to the CPU voltage. It is usually on because of Secure Boot.");
        if (state.RegisterWrites == "off")
            problems.Add("The kernel option msr.allow_writes=off blocks access to the CPU voltage.");
        // Even a read of the offsets has to write a command first.
        if (problems.Count > blocked)
            return state;

        try
        {
            var mailbox = new VoltageMailbox(msr);
            settings = Planes.Select(p => mailbox.Read(p.Index)).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problems.Add($"The current offsets cannot be read, so they could not be restored ({e.Message.TrimEnd('.')}).");
            return state;
        }

        if (settings.Any(s => s.IsFixed))
        {
            problems.Add("The BIOS sets a fixed CPU voltage instead of an offset.");
            return state;
        }

        return state with { CoreMillivolts = settings[0].Millivolts, CacheMillivolts = settings[1].Millivolts };
    }

    private static string? CpuInfo(Sysfs sysfs, string field) =>
        sysfs.Read("proc/cpuinfo")?.Split('\n').Select(l => l.Split(':', 2)).FirstOrDefault(p => p.Length == 2 && p[0].Trim() == field)?[1].Trim();

    private static bool? Bit(ulong? value, int bit) => value is { } v ? (v >> bit & 1) == 1 : null;

    private static ulong? ReadRegister(IMsr msr, uint register)
    {
        try
        {
            return msr.Read(register);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            throw new CommandException(Environment.IsPrivilegedProcess
                ? "The kernel does not allow reading CPU registers. Nothing was changed."
                : "Reading the CPU voltage needs root; run the same command with sudo. Nothing was changed.");
        }
    }

    private static void Print(CpuVoltageState state, TextWriter output)
    {
        Line("CPU", state.Cpu ?? "unknown");
        Line("Core offset", Offset(state.CoreMillivolts));
        Line("Cache offset", Offset(state.CacheMillivolts));
        Line("Overclocking lock", OnOff(state.OverclockingLock));
        Line("Undervolt protection", OnOff(state.UndervoltProtection));
        Line("Kernel lockdown", state.KernelLockdown ?? "unknown");
        Line("Register writes", state.RegisterWrites ?? "unknown");
        foreach (var problem in state.Problems.DefaultIfEmpty("No lock found. Only setting an offset proves that the CPU accepts it."))
            output.WriteLine(problem);

        string Offset(int? millivolts) => millivolts is { } value ? $"{value} mV" : "unknown";
        string OnOff(bool? value) => value switch { true => "on", false => "off", null => "unknown" };
        void Line(string name, string value) => output.WriteLine($"{name + ":",-22} {value}");
    }
}

/// <summary>Null means unknown, which is not the same as unlocked.</summary>
/// <param name="Problems">Why the offsets cannot be changed. Empty means that no reason was found, not that it will work.</param>
public sealed record CpuVoltageState(
    string? Cpu,
    int? CoreMillivolts,
    int? CacheMillivolts,
    bool? OverclockingLock,
    bool? UndervoltProtection,
    string? KernelLockdown,
    string? RegisterWrites,
    int LowestMillivolts,
    int MaxStepMillivolts,
    IReadOnlyList<string> Problems);
