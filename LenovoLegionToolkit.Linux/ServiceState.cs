using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Linux;

/// <param name="Values">Null when nothing is saved.</param>
/// <param name="State">What the service did with it since the boot.</param>
public sealed record SavedState(TuningKind Kind, string Name, string Label, string? Values, string State);

/// <summary>The background service and what it did, read from files, so that every user may ask and the service needs no socket.</summary>
/// <param name="Skipped">Why the saved tuning was not loaded at this boot, or null.</param>
public sealed record ServiceState(bool Installed, bool Enabled, bool Running, string? Skipped, IReadOnlyList<SavedState> Saved, string? TuningProblem)
{
    public const string Unit = "blackbook-service.service";
    public const string UnitFile = $"etc/systemd/system/{Unit}";
    public const string EnabledLink = $"etc/systemd/system/multi-user.target.wants/{Unit}";
    public const string Processes = $"sys/fs/cgroup/system.slice/{Unit}/cgroup.procs";

    public bool IsOk => Running && Enabled && Skipped is null && TuningProblem is null;

    /// <summary>What to do about the service itself, and about tuning that it did not load.</summary>
    public IReadOnlyList<string> Problems => new[]
    {
        !Installed ? "The background service is not installed; run \"sudo ./install.sh\" from the download."
            : (Running, Enabled) switch
            {
                (false, false) => $"The background service is NOT running and does not start at boot; run \"sudo systemctl enable --now {Unit}\".",
                (false, true) => $"The background service is NOT running; run \"sudo systemctl restart {Unit}\", and look into \"journalctl -u {Unit}\".",
                (true, false) => $"The background service runs, but does NOT start at boot; run \"sudo systemctl enable {Unit}\".",
                _ => null
            },
        Skipped is null ? null : $"Saved tuning was skipped at this start: {Skipped}. It is loaded again at the next start, or now with \"sudo blackbook tuning load\".",
        TuningProblem
    }.OfType<string>().ToArray();

    public static ServiceState Read(Sysfs sysfs)
    {
        var tuning = SavedTuning.Read(sysfs);
        var saved = tuning ?? SavedTuning.None;
        var auto = sysfs.Exists(AutoMode.ConfigFile) ? AutoMode.ReadSettings(sysfs) : null;
        return new(
            sysfs.Exists(UnitFile),
            // Not Exists: it is a link to an absolute path.
            new FileInfo(sysfs.FullPath(EnabledLink)) is { Exists: true } or { LinkTarget: not null },
            sysfs.Read(Processes) is { Length: > 0 },
            saved.IsEmpty ? null : sysfs.Read(TuningState.SkipFile),
            SavedTuning.Kinds.Select(k => new SavedState(k.Kind, k.Name, k.Label, saved.Describe(k.Kind), State(k.Kind))).ToArray(),
            tuning is null ? $"/{SavedTuning.File} is not what Blackbook wrote, so nothing of it is loaded; save the values again, or run \"sudo blackbook tuning off\"." : null);

        string State(TuningKind kind)
        {
            if (saved.Describe(kind) is null)
                return "not saved";
            if (TuningState.IsByHand(sysfs, kind))
                return "changed by hand; left alone until the next start";
            if (sysfs.Read(TuningState.StateFile(kind)) is { } state)
                return state;
            if (sysfs.Exists(TuningState.SkipFile))
                return "skipped at this start";
            return kind == TuningKind.CustomMode && auto is not null && auto.Battery != PowerMode.Custom && auto.Mains != PowerMode.Custom
                ? "not used, because the automatic modes do not include custom"
                : "not loaded yet";
        }
    }

    public void Print(TextWriter output)
    {
        output.WriteLine($"Background service: {(Running ? "running" : "NOT running")}");
        output.WriteLine($"Starts at boot:     {(Enabled ? "yes" : "NO")}");
        PrintTuning(output);
        foreach (var problem in Problems)
            output.WriteLine(problem);
    }

    public void PrintTuning(TextWriter output)
    {
        foreach (var kind in Saved)
        {
            output.WriteLine($"{$"Saved {kind.Name}:",-19} {kind.Values ?? "nothing"}");
            if (kind.Values is not null)
                output.WriteLine($"{"",-19} {kind.State}");
        }
    }
}
