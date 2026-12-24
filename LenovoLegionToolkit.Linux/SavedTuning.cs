using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Linux;

/// <param name="MaxClock">Null when no cap was known; the driver cannot report one.</param>
public sealed record GpuTuning(int Core, int Memory, int? MaxClock)
{
    public string[] Requests => MaxClock is { } cap ? [$"core={Core}", $"memory={Memory}", $"max-clock={cap}"] : [$"core={Core}", $"memory={Memory}"];
}

/// <summary>Tuning that the background service loads at each boot. Null means that the kind is not saved.</summary>
public sealed record SavedTuning(IReadOnlyList<KeyValuePair<string, int>>? Limits, GpuTuning? Gpu, int? CpuVoltage)
{
    public const string File = "etc/blackbook/tuning.conf";
    public const string ModuleFile = "etc/modules-load.d/blackbook.conf";

    public static readonly SavedTuning None = new(null, null, null);

    /// <summary>The names on the command line and in the file, in the order in which they are loaded.</summary>
    public static readonly IReadOnlyList<(TuningKind Kind, string Name, string Label)> Kinds =
    [
        (TuningKind.CustomMode, "limits", "Power limits"),
        (TuningKind.CpuVoltage, "cpu-voltage", "CPU voltage"),
        (TuningKind.GpuOverclock, "gpu", "GPU")
    ];

    public static string NameOf(TuningKind kind) => Kinds.Single(k => k.Kind == kind).Name;

    public bool IsEmpty => Limits is null && Gpu is null && CpuVoltage is null;

    /// <summary>The values of one kind as text, or null when it is not saved.</summary>
    public string? Describe(TuningKind kind) => kind switch
    {
        TuningKind.CustomMode => Limits is null ? null : string.Join(' ', Limits.Select(l => $"{l.Key}={Text(l.Value)}")),
        TuningKind.GpuOverclock => Gpu is null ? null : string.Join(' ', Gpu.Requests),
        _ => CpuVoltage is { } offset ? $"{Text(offset)} mV" : null
    };

    public SavedTuning Without(TuningKind kind) => kind switch
    {
        TuningKind.CustomMode => this with { Limits = null },
        TuningKind.GpuOverclock => this with { Gpu = null },
        _ => this with { CpuVoltage = null }
    };

    public string ToText()
    {
        var lines = new List<string> { "# Written by \"blackbook tuning save\". Do not edit: a changed file is not loaded." };
        if (Limits is not null)
            lines.AddRange(Limits.Select(l => $"{l.Key}={Text(l.Value)}").Prepend("[limits]"));
        if (CpuVoltage is { } offset)
            lines.AddRange(["[cpu-voltage]", $"offset={Text(offset)}"]);
        if (Gpu is not null)
            lines.AddRange(Gpu.Requests.Prepend("[gpu]"));
        return string.Join('\n', lines) + "\n";
    }

    /// <summary>Returns null for anything but exactly what <see cref="ToText"/> writes.</summary>
    public static SavedTuning? Parse(string text)
    {
        var sections = new Dictionary<string, List<KeyValuePair<string, int>>>();
        List<KeyValuePair<string, int>>? section = null;
        foreach (var line in text.Split('\n').Skip(1))
        {
            if (line.StartsWith('['))
                sections[line] = section = [];
            else if (line.Split('=') is [var name, var value] && section is not null && int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
                section.Add(new(name, number));
        }

        int? Value(string from, string name) => sections.GetValueOrDefault(from)?.Where(p => p.Key == name).Select(p => (int?)p.Value).FirstOrDefault();

        var saved = new SavedTuning(
            sections.GetValueOrDefault("[limits]"),
            Value("[gpu]", "core") is { } core && Value("[gpu]", "memory") is { } memory ? new(core, memory, Value("[gpu]", "max-clock")) : null,
            Value("[cpu-voltage]", "offset"));

        // Whatever was not understood, repeated, or in another order is missing or different here.
        return !saved.IsEmpty && saved.Limits is not { Count: 0 } && saved.ToText() == text ? saved : null;
    }

    /// <returns>Null when the file is not what Blackbook wrote; nothing of it may be used then.</returns>
    public static SavedTuning? Read(Sysfs sysfs)
    {
        if (!sysfs.Exists(File))
            return None;
        try
        {
            return Parse(System.IO.File.ReadAllText(sysfs.FullPath(File)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>What the service tells everyone about the saved tuning, in files below /run, which is emptied at boot.</summary>
public static class TuningState
{
    public const string Loaded = "loaded";
    public const string LoadRequest = "run/blackbook/load-tuning";
    public const string SkipFile = "run/blackbook/tuning-skipped";

    public static string StateFile(TuningKind kind) => $"run/blackbook/tuning-{SavedTuning.NameOf(kind)}";

    /// <summary>Exists while values that were set by hand are active. The service leaves them alone.</summary>
    public static string ByHandFile(TuningKind kind) => $"run/blackbook/by-hand-{SavedTuning.NameOf(kind)}";

    public static bool IsByHand(Sysfs sysfs, TuningKind kind) => sysfs.Exists(ByHandFile(kind));

    /// <summary>Notes that a command changes this kind by hand, before it does.</summary>
    public static int ByHand(Sysfs sysfs, bool dryRun, Func<int> change, params TuningKind[] kinds)
    {
        if (dryRun)
            return change();

        var added = kinds.Where(k => !IsByHand(sysfs, k)).ToArray();
        Note(kinds, $"{Trying}{Environment.ProcessId}");
        var kept = false;
        try
        {
            var code = change();
            kept = code == 0;
            return code;
        }
        finally
        {
            foreach (var kind in added.Where(_ => !kept))
                RootFile.Delete(sysfs, ByHandFile(kind));
            if (kept)
                Note(kinds, "set by hand");
        }

        void Note(IEnumerable<TuningKind> all, string text)
        {
            foreach (var kind in all)
            {
                try
                {
                    RootFile.Write(sysfs, ByHandFile(kind), text);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Without root the change itself is refused as well.
            }
        }
    }

    /// <summary>Whether new values are active that the user has not kept yet.</summary>
    public static bool IsOnTrial(Sysfs sysfs, TuningKind kind) =>
        sysfs.Read(ByHandFile(kind)) is { } note && note.StartsWith(Trying) && sysfs.DirectoryExists($"proc/{note[Trying.Length..]}");

    private const string Trying = "trying ";
}
