using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Linux;

/// <summary>Clock offsets and the clock cap of the NVIDIA GPU. A cap plus a positive core offset is an undervolt.</summary>
public sealed class Gpu : IDisposable
{
    internal const string None = "no NVIDIA GPU found (it may be switched off)";
    private const string CoreOffset = "core offset";
    private const string Asleep = "asleep; not asked for details because that would wake it";

    private readonly Sysfs _sysfs;
    private readonly INvidiaGpu _device;

    private Gpu(Sysfs sysfs, INvidiaGpu device)
    {
        _sysfs = sysfs;
        _device = device;
    }

    public void Dispose() => _device.Dispose();

    public static int Set(string[] requests, bool dryRun, Sysfs sysfs, Func<string, INvidiaGpu> open, TextReader input, TextWriter output, TimeProvider? time, CancellationToken stop)
    {
        using var gpu = Open(sysfs, open);
        var changes = gpu.Plan(requests);
        if (changes.Count == 0)
        {
            output.WriteLine("Already set; nothing to change.");
            return 0;
        }

        if (!dryRun)
            gpu.CheckWritable();

        foreach (var change in changes)
            output.WriteLine($"{(dryRun ? "Would set" : "Setting")} {change}");
        if (changes.FirstOrDefault(c => c.ReadBack is null) is { } cap)
            output.WriteLine("The driver cannot report the current max clock. " + (cap.Previous is { } last
                ? $"Undo sets it back to {last} MHz, the last cap set with blackbook; a newer one from another tool is lost."
                : "Undo removes the cap, including one that another tool may have set."));
        if (dryRun)
            return 0;

        return Trial.Run(TuningKind.GpuOverclock, () => Apply(changes), () => Undo(changes), input, output, time, stop) ? 0 : 1;
    }

    /// <summary>Reads what is active, for saving. The max clock is the last one set with blackbook, because the driver cannot report it.</summary>
    public static GpuTuning ReadForSaving(Sysfs sysfs, Func<string, INvidiaGpu> open)
    {
        using var gpu = Open(sysfs, open);
        try
        {
            var tuning = new GpuTuning(gpu._device.ReadOffset(GpuClock.Core).Current, gpu._device.ReadOffset(GpuClock.Memory).Current, gpu.LastCap);
            // The same checks as at each load.
            gpu.Plan(tuning.Requests);
            return tuning;
        }
        catch (GpuException e)
        {
            throw new CommandException($"The GPU offsets cannot be read: {e.Message}.");
        }
    }

    /// <summary>Whether the saved values are certainly active. A cap alone never is, because the driver cannot report it.</summary>
    public static bool IsActive(GpuTuning tuning, Sysfs sysfs, Func<string, INvidiaGpu> open)
    {
        using var gpu = Open(sysfs, open);
        try
        {
            return gpu._device.ReadOffset(GpuClock.Core).Current == tuning.Core
                && gpu._device.ReadOffset(GpuClock.Memory).Current == tuning.Memory
                // The driver forgets the offsets and the cap together.
                && (tuning.MaxClock is null || tuning.Core != 0 || tuning.Memory != 0);
        }
        catch (GpuException e)
        {
            throw new CommandException($"The GPU offsets cannot be read: {e.Message}.");
        }
    }

    /// <summary>
    /// Sets saved values without a trial, but with the same checks. One refused value stops them all: a core offset
    /// without its cap would reach clocks at which it was never tried.
    /// </summary>
    public static void Load(GpuTuning tuning, Sysfs sysfs, Func<string, INvidiaGpu> open, TextWriter output)
    {
        using var gpu = Open(sysfs, open);
        var changes = gpu.Plan(tuning.Requests);
        gpu.CheckWritable();
        Apply(changes);
        output.WriteLine($"GPU: {string.Join(' ', tuning.Requests)}");
    }

    public static bool IsPresent(Sysfs sysfs) => Find(sysfs) is not null;

    public static bool IsAwake(Sysfs sysfs) =>
        Find(sysfs) is { } address && sysfs.Read($"sys/bus/pci/devices/{address}/power/runtime_status") is not ("suspended" or "suspending");

    public static int Reset(bool dryRun, Sysfs sysfs, Func<string, INvidiaGpu> open, TextWriter output, TextWriter error)
    {
        using var gpu = Open(sysfs, open);
        return gpu.Reset(dryRun, output, error);
    }

    /// <summary>Also fine without an NVIDIA GPU or driver: nothing can have been set there.</summary>
    public static int ResetIfPresent(bool dryRun, Sysfs sysfs, Func<string, INvidiaGpu> open, TextWriter output, TextWriter error)
    {
        if (Find(sysfs) is not { } address)
            return 0;

        try
        {
            using var gpu = new Gpu(sysfs, open(address));
            return gpu.Reset(dryRun, output, error);
        }
        catch (GpuException e) when (e.Unsupported)
        {
            return 0;
        }
        catch (Exception e) when (e is GpuException or CommandException)
        {
            error.WriteLine($"The GPU was not reset: {e.Message.TrimEnd('.')}.");
            return 1;
        }
    }

    public static GpuStatus? ReadStatus(Sysfs sysfs, Func<string, INvidiaGpu> open, IDictionary<string, string> unavailable)
    {
        if (Find(sysfs) is not { } address)
        {
            unavailable["gpu"] = None;
            return null;
        }

        // Opening the driver library wakes the GPU, which costs battery.
        if (sysfs.Read($"sys/bus/pci/devices/{address}/power/runtime_status") is "suspended" or "suspending")
        {
            unavailable["gpu"] = Asleep;
            return new(true, null, null, null, null, null, null, null);
        }

        try
        {
            using var gpu = new Gpu(sysfs, open(address));
            var device = gpu._device;
            return new(false, device.Name, device.DriverVersion,
                Try("gpuCore", () => Offset(GpuClock.Core)),
                Try("gpuMemory", () => Offset(GpuClock.Memory)),
                Try("gpuMaxClock", () => new MaxClockStatus(gpu.LastCap, gpu.SupportedClocks())),
                device.Watts, device.LimitWatts);

            OffsetStatus Offset(GpuClock clock)
            {
                var offset = device.ReadOffset(clock);
                return new(offset.Current, offset.Min, offset.Max);
            }
        }
        catch (GpuException e)
        {
            unavailable["gpu"] = e.Message;
            return null;
        }

        T? Try<T>(string key, Func<T> read) where T : class
        {
            try
            {
                return read();
            }
            catch (GpuException e)
            {
                unavailable[key] = e.Message;
                return null;
            }
        }
    }

    private static string? Find(Sysfs sysfs) => FindAll(sysfs).FirstOrDefault();

    internal static IReadOnlyList<string> FindAll(Sysfs sysfs) => sysfs.Directories("sys/bus/pci/devices")
        // The same card also has an audio device.
        .Where(d => sysfs.Read($"{d}/vendor") == "0x10de" && sysfs.Read($"{d}/class")?.StartsWith("0x03") == true)
        .Select(d => Path.GetFileName(d)!)
        .ToArray();

    private static Gpu Open(Sysfs sysfs, Func<string, INvidiaGpu> open)
    {
        var address = Find(sysfs) ?? throw new CommandException($"GPU tuning is not possible: {None}.");
        try
        {
            return new(sysfs, open(address));
        }
        catch (GpuException e)
        {
            throw new CommandException($"GPU tuning is not possible: {e.Message}.");
        }
    }

    private void CheckWritable()
    {
        if (!_device.MayWrite)
            throw new CommandException("Changing this needs root; run the same command with sudo. Nothing was changed.");
    }

    private IReadOnlyList<GpuChange> Plan(string[] requests)
    {
        GpuChange? core = null, memory = null, cap = null;
        var refusals = new List<string>();
        var names = new HashSet<string>();
        foreach (var request in requests)
        {
            var parts = request.Split('=', 2);
            var (name, text) = (parts[0], parts[1]);
            try
            {
                if (name is not ("core" or "memory" or "max-clock"))
                    refusals.Add($"{name}: not offered. Settings: core, memory, max-clock");
                else if (!names.Add(name))
                    refusals.Add($"{name}: given more than once");
                else if (name == "max-clock" && text == "off")
                    cap = Cap(null);
                else if (!int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
                    refusals.Add($"{name}: \"{text}\" is not a whole number of MHz");
                else if (name == "core")
                    core = PlanOffset(name, GpuClock.Core, value);
                else if (name == "memory")
                    memory = PlanOffset(name, GpuClock.Memory, value);
                else if (CapRefusal(value) is { } refusal)
                    refusals.Add($"{name}: {refusal}");
                else
                    cap = Cap(value);
            }
            catch (GpuException e)
            {
                refusals.Add($"{name}: {e.Message}");
            }
        }

        if (refusals.Count > 0)
            throw new CommandException(string.Join(Environment.NewLine, refusals) + Environment.NewLine + "Nothing was changed.");

        // High clocks and a high core offset must never meet on the way: lower the offset before the cap changes, raise it after.
        var changes = core?.Value < core?.Previous ? new[] { core, cap, memory } : [cap, core, memory];
        return changes.OfType<GpuChange>().Where(c => c.ReadBack is null || c.Value != c.Previous).ToArray();

        GpuChange? PlanOffset(string name, GpuClock clock, int value)
        {
            var (current, min, max) = _device.ReadOffset(clock);
            var range = new TuningRange(min, max, 1, [], null);
            if (range.Check(value) == TuningCheck.Valid)
                return Offset(clock, current, value);

            refusals.Add(range.IsKnown
                ? $"{name}: {value} is outside the range the driver reports ({min}..{max} MHz)"
                : $"{name}: the driver does not report a usable range");
            return null;
        }
    }

    private string? CapRefusal(int value)
    {
        var clocks = SupportedClocks();
        if (clocks.Contains(value))
            return null;
        if (value < clocks[0] || value > clocks[^1])
            return $"{value} is outside the clocks the driver supports ({clocks[0]}..{clocks[^1]} MHz)";
        return $"{value} is not a clock the driver supports; the nearest are {clocks.Last(c => c < value)} and {clocks.First(c => c > value)} MHz";
    }

    private IReadOnlyList<int> SupportedClocks() =>
        _device.SupportedClocks() is { Count: > 0 } clocks ? clocks : throw new GpuException("the driver does not report the supported clocks");

    private GpuChange Offset(GpuClock clock, int? previous, int? value) => new(
        NameOf(clock), previous, value,
        v => _device.SetOffset(clock, v!.Value),
        () => _device.ReadOffset(clock).Current);

    private static string NameOf(GpuClock clock) => clock == GpuClock.Core ? CoreOffset : "memory offset";

    private GpuChange Cap(int? value) => new("max clock", LastCap, value, SetCap, null);

    // The driver cannot tell, so remember our own cap. /run is emptied at boot, which is when the driver forgets it too.
    private string CapFile => _sysfs.FullPath("run/blackbook/gpu-max-clock");

    private int? LastCap => _sysfs.ReadNumber("run/blackbook/gpu-max-clock") is { } cap and > 0 and <= int.MaxValue ? (int)cap : null;

    private void SetCap(int? cap)
    {
        if (cap is { } max)
            _device.LockClocks(SupportedClocks()[0], max);
        else
            _device.UnlockClocks();

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CapFile)!);
            if (cap is null)
                File.Delete(CapFile);
            else
                File.WriteAllText(CapFile, cap.Value.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new GpuException($"cannot remember the max clock: {e.Message.TrimEnd('.')}");
        }
    }

    private static void Apply(IReadOnlyList<GpuChange> changes)
    {
        var attempted = new Stack<GpuChange>();
        foreach (var change in changes)
        {
            attempted.Push(change);
            try
            {
                change.Write(change.Value);

                // Check the earlier ones too: some drivers let one offset overwrite another.
                foreach (var c in attempted)
                    c.Check(c.Value);
            }
            catch (GpuException e)
            {
                var failed = PutBack(attempted);
                throw new CommandException($"Setting the {change.Name} to {Text(change.Value)} failed: {e.Message}. "
                    + (failed.Count == 0 ? "The previous values were restored." : $"COULD NOT RESTORE {string.Join(", ", failed)}."));
            }
        }
    }

    private static void Undo(IReadOnlyList<GpuChange> changes)
    {
        var failed = PutBack(changes.Reverse());
        if (failed.Count > 0)
            throw new CommandException($"COULD NOT RESTORE {string.Join(", ", failed)}. Restart the laptop to be safe.");
    }

    private int Reset(bool dryRun, TextWriter output, TextWriter error)
    {
        var changes = new List<GpuChange>();
        foreach (var clock in new[] { GpuClock.Core, GpuClock.Memory })
        {
            int? current = null;
            try
            {
                current = _device.ReadOffset(clock).Current;
            }
            catch (GpuException e) when (e.Unsupported)
            {
                output.WriteLine($"{NameOf(clock)}: left alone, {e.Message}");
                continue;
            }
            catch (GpuException) { } // The write below still can work, and reports it when it does not.

            changes.Add(Offset(clock, 0, current));
        }

        changes.Add(new("max clock", null, LastCap, SetCap, null));

        if (dryRun)
        {
            foreach (var change in changes)
                output.WriteLine($"Would reset the {change.Name} to {Text(change.Previous)}");
            return 0;
        }

        CheckWritable();
        var failed = PutBack(changes, (change, problem) => output.WriteLine(problem is null
            ? $"{change.Name}: {Text(change.Previous)}"
            : $"{change.Name}: left alone, {problem}"));
        if (failed.Count == 0)
            return 0;

        error.WriteLine($"COULD NOT RESET {string.Join(", ", failed)}.");
        return 1;
    }

    /// <summary>Writes the previous values and returns what failed. Goes on after a failure, except that a cap stays while the core offset is wrong.</summary>
    private static IReadOnlyList<string> PutBack(IEnumerable<GpuChange> changes, Action<GpuChange, string?>? report = null)
    {
        var failed = new List<string>();
        var coreFailed = false;
        foreach (var change in changes)
        {
            var isCap = change.ReadBack is null;
            if (isCap && coreFailed)
            {
                failed.Add($"{change.Name} (left as it is because of the core offset)");
                continue;
            }

            try
            {
                change.Write(change.Previous);
                change.Check(change.Previous);
                report?.Invoke(change, null);
            }
            catch (GpuException e) when (isCap && e.Unsupported && report is not null)
            {
                report(change, e.Message);
            }
            catch (GpuException e)
            {
                failed.Add($"{change.Name} to {Text(change.Previous)} ({e.Message})");
                coreFailed |= change.Name == CoreOffset;
            }
        }

        return failed;
    }

    internal static string Text(int? megahertz) => megahertz is { } value ? value.ToString(CultureInfo.InvariantCulture) + " MHz" : "off";
}

/// <param name="ReadBack">Null for the max clock, which the driver cannot report.</param>
internal sealed record GpuChange(string Name, int? Previous, int? Value, Action<int?> Write, Func<int?>? ReadBack)
{
    public void Check(int? expected)
    {
        if (ReadBack is null)
            return;

        for (var attempt = 0; ReadBack() != expected; attempt++)
        {
            if (attempt == 4)
                throw new GpuException($"the {Name} reads back as {Gpu.Text(ReadBack())} instead of {Gpu.Text(expected)}");
            Thread.Sleep(50);
        }
    }

    public override string ToString() =>
        $"{Name}: {(ReadBack is null && Previous is null ? "not known" : Gpu.Text(Previous))} -> {Gpu.Text(Value)}";
}

/// <param name="Asleep">When true everything else is null, because reading it would wake the GPU.</param>
/// <param name="LimitWatts">The limit that the driver enforces right now.</param>
public sealed record GpuStatus(bool Asleep, string? Name, string? DriverVersion, OffsetStatus? Core, OffsetStatus? Memory, MaxClockStatus? MaxClock, double? Watts, double? LimitWatts);

/// <summary>Offsets in MHz.</summary>
public sealed record OffsetStatus(int Offset, int Min, int Max);

/// <param name="LastSet">The cap last set with blackbook since the last boot; the driver cannot confirm it.</param>
public sealed record MaxClockStatus(int? LastSet, IReadOnlyList<int> Choices);
