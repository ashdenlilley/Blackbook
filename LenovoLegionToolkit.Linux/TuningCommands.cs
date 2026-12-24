using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Linux;

/// <summary>"blackbook tuning": which values the background service loads at each boot. Saving takes what is active now.</summary>
public static class TuningCommands
{
    public static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Whether these arguments are one of the commands that change something, and nothing else.</summary>
    public static bool IsChange(string[] args) => args switch
    {
        ["tuning", "load"] => true,
        ["tuning", "save" or "off", .. var names] => Parse(names) is not null,
        _ => false
    };

    /// <summary>Returns null on wrong usage.</summary>
    public static int? Run(string[] options, bool dryRun, bool isRoot, Sysfs sysfs, Func<string, INvidiaGpu> openGpu, TextWriter output)
    {
        switch (options)
        {
            case [] when !dryRun:
                Show(sysfs, output);
                return 0;
            case ["save", .. var names] when Parse(names) is { } kinds:
                Save(kinds, isAll: names.Length == 0, dryRun, isRoot, sysfs, openGpu, output);
                return 0;
            case ["off", .. var names] when Parse(names) is { } kinds:
                Forget(kinds, dryRun, isRoot, sysfs, output);
                return 0;
            case ["load"] when !dryRun:
                Load(isRoot, sysfs, output);
                return 0;
            default:
                return null;
        }
    }

    /// <summary>No name means all of them.</summary>
    private static IReadOnlyList<TuningKind>? Parse(string[] names) =>
        names.All(n => SavedTuning.Kinds.Any(k => k.Name == n)) && names.Distinct().Count() == names.Length
            ? SavedTuning.Kinds.Where(k => names.Length == 0 || names.Contains(k.Name)).Select(k => k.Kind).ToArray()
            : null;

    private static void Show(Sysfs sysfs, TextWriter output)
    {
        var state = ServiceState.Read(sysfs);
        state.PrintTuning(output);
        foreach (var problem in state.Problems)
            output.WriteLine(problem);
    }

    private static void Save(IReadOnlyList<TuningKind> kinds, bool isAll, bool dryRun, bool isRoot, Sysfs sysfs, Func<string, INvidiaGpu> openGpu, TextWriter output)
    {
        if (!isRoot && !dryRun)
            throw new CommandException("Saving needs root; run the same command with sudo. Nothing was saved.");

        // A damaged file is replaced as a whole.
        var saved = SavedTuning.Read(sysfs) ?? SavedTuning.None;
        var done = new List<TuningKind>();
        var refusals = new List<string>();
        var leftOut = new List<string>();
        foreach (var kind in kinds)
        {
            try
            {
                if (TuningState.IsOnTrial(sysfs, kind))
                    throw new CommandException("New values are still on trial. Keep them first.");
                saved = kind switch
                {
                    TuningKind.CustomMode => saved with { Limits = SavedLimits.ReadForSaving(sysfs, leftOut) },
                    TuningKind.CpuVoltage => saved with { CpuVoltage = CpuVoltage.ReadForSaving(sysfs) },
                    _ => saved with { Gpu = ReadGpu(sysfs, openGpu) }
                };
                done.Add(kind);
            }
            catch (CommandException e)
            {
                refusals.Add($"{SavedTuning.NameOf(kind)}: {e.Message}");
            }
        }

        // Without names, what has nothing to save is only mentioned.
        if (refusals.Count > 0 && (!isAll || done.Count == 0))
            throw new CommandException(string.Join(Environment.NewLine, refusals.Append("Nothing was saved.")));

        if (!dryRun)
        {
            try
            {
                if (done.Contains(TuningKind.CpuVoltage))
                    RootFile.Write(sysfs, SavedTuning.ModuleFile, "# Written by \"blackbook tuning save\": the saved CPU voltage needs this module.\nmsr\n");
                foreach (var kind in done)
                    RootFile.Delete(sysfs, TuningState.ByHandFile(kind));
                RootFile.Write(sysfs, SavedTuning.File, saved.ToText());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new CommandException($"The values could not be saved: {e.Message}");
            }
        }

        foreach (var kind in done)
            output.WriteLine($"{(dryRun ? "Would save" : "Saved")} {SavedTuning.NameOf(kind)}: {saved.Describe(kind)}");
        foreach (var refusal in leftOut.Concat(refusals))
            output.WriteLine($"Not saved: {refusal}");
        if (done.Contains(TuningKind.GpuOverclock) && saved.Gpu!.MaxClock is null)
            output.WriteLine("No max clock was set with blackbook since the last start, and the driver cannot report one, so none is saved.");
        if (dryRun)
            return;

        var state = ServiceState.Read(sysfs);
        foreach (var problem in state.Problems)
            output.WriteLine(problem);
        output.WriteLine("The service loads them at each start and after sleep. If the laptop freezes, the next start skips them once.");
        if (done.Contains(TuningKind.CustomMode) && state.Saved.Single(s => s.Kind == TuningKind.CustomMode).State.StartsWith("not used"))
            output.WriteLine("The automatic modes do not include custom, so the limits are not used at the start. To use them, run for example \"sudo blackbook auto on mains=custom\".");
    }

    private static GpuTuning ReadGpu(Sysfs sysfs, Func<string, INvidiaGpu> openGpu) =>
        Gpu.ReadForSaving(sysfs, openGpu) is var tuning && tuning is { Core: 0, Memory: 0, MaxClock: null }
            ? throw new CommandException("The GPU has no tuning that could be saved.")
            : tuning;

    private static void Forget(IReadOnlyList<TuningKind> kinds, bool dryRun, bool isRoot, Sysfs sysfs, TextWriter output)
    {
        // A file that cannot be understood is forgotten as a whole.
        var saved = SavedTuning.Read(sysfs);
        var left = kinds.Aggregate(saved ?? SavedTuning.None, (tuning, kind) => tuning.Without(kind));
        if (saved is not null && kinds.All(k => saved.Describe(k) is null))
        {
            output.WriteLine("Nothing is saved; nothing to change.");
            return;
        }

        if (!dryRun)
        {
            if (!isRoot)
                throw new CommandException("Changing this needs root; run the same command with sudo. Nothing was changed.");
            try
            {
                if (!left.IsEmpty)
                    RootFile.Write(sysfs, SavedTuning.File, left.ToText());
                else if (!RootFile.Delete(sysfs, SavedTuning.File))
                    throw new CommandException($"COULD NOT REMOVE /{SavedTuning.File}.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new CommandException($"COULD NOT CHANGE /{SavedTuning.File}: {e.Message}");
            }

            if (left.CpuVoltage is null)
                RootFile.Delete(sysfs, SavedTuning.ModuleFile);
        }

        output.WriteLine($"{(dryRun ? "Would forget" : "Forgot")} {string.Join(", ", kinds.Select(SavedTuning.NameOf))}. What is active stays until it is reset or the laptop restarts.");
        if (left.Limits is null && AutoMode.Read(sysfs).Settings is { } auto && (auto.Battery == PowerMode.Custom || auto.Mains == PowerMode.Custom))
            output.WriteLine("The automatic modes use custom, which is not set without saved limits. Choose another mode with \"sudo blackbook auto on\".");
    }

    private static void Load(bool isRoot, Sysfs sysfs, TextWriter output)
    {
        if (!isRoot)
            throw new CommandException("Loading needs root; run the same command with sudo. Nothing was changed.");
        if (SavedTuning.Read(sysfs) is not { IsEmpty: false })
            throw new CommandException("There is no saved tuning that could be loaded. Nothing was changed.");
        if (!ServiceState.Read(sysfs).Running)
            throw new CommandException($"The background service is not running; run \"sudo systemctl restart {ServiceState.Unit}\". Nothing was changed.");

        try
        {
            RootFile.Write(sysfs, TuningState.LoadRequest, "");
            // The service removes the request when it is done.
            for (var waited = TimeSpan.Zero; sysfs.Exists(TuningState.LoadRequest); waited += TimeSpan.FromMilliseconds(100))
            {
                if (waited > LoadTimeout)
                    throw new CommandException($"The background service does not answer; look into \"journalctl -u {ServiceState.Unit}\".");
                Thread.Sleep(100);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CommandException($"The background service cannot be asked: {e.Message}");
        }

        Show(sysfs, output);
    }
}
