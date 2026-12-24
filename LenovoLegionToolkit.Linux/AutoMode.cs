using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LenovoLegionToolkit.Linux;

/// <summary>The power mode for each power source, as saved for root in <see cref="AutoMode.ConfigFile"/>.</summary>
public sealed record AutoSettings(string Battery, string Mains)
{
    public string For(bool onMains) => onMains ? Mains : Battery;

    // A section for each power source leaves room for more than the mode.
    public string ToText() => $"""
        # Written by "blackbook auto on". "blackbook auto off" removes it.
        [battery]
        mode={Battery}
        [mains]
        mode={Mains}

        """;

    /// <summary>Returns null for anything but exactly what <see cref="ToText"/> writes: an unknown setting must not be ignored.</summary>
    public static AutoSettings? Parse(string text)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#').ToArray();
        return lines is ["[battery]", var battery, "[mains]", var mains] && Mode(battery) is { } b && Mode(mains) is { } m ? new(b, m) : null;

        static string? Mode(string line) => line.StartsWith("mode=") && line.Length > 5 ? line[5..] : null;
    }
}

/// <param name="Settings">Null when automatic modes are off, or when <paramref name="Problem"/> says why they are unreadable.</param>
/// <param name="LimitsSaved">Whether "custom" can be chosen, which is useless without saved limits.</param>
/// <param name="OtherTools">Running programs that may change the power mode as well.</param>
public sealed record AutoState(bool IsOn, AutoSettings? Settings, string? Problem, bool? OnMains, bool LimitsSaved, IReadOnlyList<string> OtherTools)
{
    public string? Warning => OtherTools.Count == 0 ? null
        : $"{string.Join(" and ", OtherTools)} is running. It, or a desktop that uses it, may also change the power mode when the charger changes; choose the modes in one place only.";
}

/// <summary>One power mode on battery and another on mains. The commands only change the settings; the background service follows them.</summary>
public sealed class AutoMode
{
    public const string ConfigFile = "etc/blackbook/auto.conf";

    /// <summary>The power source that was handled last. /run is emptied at boot, so that the mode is set once at each start.</summary>
    public const string SourceFile = "run/blackbook/auto-source";

    /// <summary>How long a power source must stay the same before the mode follows it.</summary>
    public static readonly TimeSpan Settled = TimeSpan.FromSeconds(2);

    /// <summary>The same when only the battery says that it is charging, which it may still do shortly after the charger is gone.</summary>
    public static readonly TimeSpan SettledWhenDoubtful = TimeSpan.FromSeconds(10);

    public bool IsRoot { get; init; } = Environment.IsPrivilegedProcess;

    /// <summary>Returns the exit code, or null for wrong usage.</summary>
    public int? Run(string[] options, bool dryRun, Sysfs sysfs, TextWriter output)
    {
        switch (options)
        {
            case [] when !dryRun:
                Print(Read(sysfs), sysfs, output);
                return 0;
            case ["on", .. var modes] when modes.All(m => m.StartsWith("battery=") || m.StartsWith("mains=")):
                TurnOn(Plan(sysfs, modes), dryRun, sysfs, output);
                return 0;
            case ["off"]:
                TurnOff(dryRun, sysfs, output);
                return 0;
            default:
                return null;
        }
    }

    public static AutoState Read(Sysfs sysfs)
    {
        var (onMains, _) = ReadSource(sysfs);
        var tools = Doctor.PowerTools(sysfs);
        var limitsSaved = SavedTuning.Read(sysfs)?.Limits is not null;
        if (!sysfs.Exists(ConfigFile))
            return new(false, null, null, onMains, limitsSaved, tools);

        var settings = ReadSettings(sysfs);
        var problem = settings is null ? $"/{ConfigFile} cannot be read or holds unknown settings; turn automatic modes on again."
            : new[] { settings.Battery, settings.Mains }.Contains(PowerMode.Custom) && !limitsSaved
                ? "The \"custom\" mode will not be set, because no limits are saved."
            : PowerMode.Find(sysfs) is { } mode && new[] { settings.Battery, settings.Mains }.FirstOrDefault(m => !mode.Choices.Contains(m)) is { } gone
                ? $"This laptop does not offer the mode \"{gone}\" now, so it will not be set."
            : null;
        problem = string.Join(' ', new[] { problem }.Concat(ServiceState.Read(sysfs).Problems).OfType<string>());
        return new(true, settings, problem.Length > 0 ? problem : null, onMains, limitsSaved, tools);
    }

    public static IEnumerable<string> Choices(IEnumerable<string> modes, bool limitsSaved) => modes.Where(m => m != PowerMode.Custom || limitsSaved);

    /// <summary>Before Linux 6.19, "balanced-performance" is the normal performance mode and "performance" the Extreme one.</summary>
    public static AutoSettings Defaults(IEnumerable<string> choices) =>
        new("low-power", choices.Contains("balanced-performance") && !choices.Contains("max-power") ? "balanced-performance" : "performance");

    public static string? HandledSource(Sysfs sysfs) => sysfs.Read(SourceFile);

    /// <summary>Whether a mode was chosen for another power source since <paramref name="before"/> was read.</summary>
    public static bool HasSwitched(Sysfs sysfs, string? before) => HandledSource(sysfs) is { } now && now != before;

    /// <summary>
    /// Whether the laptop has external power. The battery alone does not tell: under a heavy load it can discharge while plugged
    /// in, and a lower mode would then make it charge, and so on. The kernel's USB-C ports are only online while they take power.
    /// </summary>
    /// <returns>Doubtful when the battery says that it charges, but no adapter does.</returns>
    public static (bool? OnMains, bool Doubtful) ReadSource(Sysfs sysfs)
    {
        var online = sysfs.Directories("sys/class/power_supply")
            .Where(s => sysfs.Read($"{s}/type") is "Mains" or "USB" && sysfs.Read($"{s}/scope") != "Device")
            .Select(s => sysfs.ReadNumber($"{s}/online"))
            .OfType<long>().ToArray();
        if (online.Any(o => o != 0))
            return (true, false);

        var onMains = new Power(sysfs).ReadDrain().OnAc;
        return (onMains, onMains == true && online.Length > 0);
    }

    private static AutoSettings Plan(Sysfs sysfs, string[] requests)
    {
        var mode = PowerMode.Find(sysfs) ?? throw new CommandException($"The power mode is {PowerMode.Unavailable}. Nothing was changed.");
        var choices = Choices(mode.Choices, SavedTuning.Read(sysfs)?.Limits is not null).ToArray();
        var settings = Defaults(choices);
        foreach (var requested in requests.GroupBy(r => r.Split('=')[0], r => r[(r.IndexOf('=') + 1)..]))
        {
            if (requested.Count() > 1)
                throw new CommandException($"{requested.Key}: given more than once. Nothing was changed.");
            settings = requested.Key == "battery" ? settings with { Battery = requested.Single() } : settings with { Mains = requested.Single() };
        }

        foreach (var name in new[] { settings.Battery, settings.Mains })
        {
            if (name == PowerMode.Custom && mode.Choices.Contains(name) && !choices.Contains(name))
                throw new CommandException("\"custom\" needs saved limits; save them first with \"sudo blackbook tuning save limits\". Nothing was changed.");
            if (!choices.Contains(name))
                throw new CommandException($"Power mode \"{name}\" is not offered. Choices: {string.Join(", ", choices)}. Nothing was changed.");
        }

        return settings;
    }

    private void TurnOn(AutoSettings settings, bool dryRun, Sysfs sysfs, TextWriter output)
    {
        if (dryRun)
        {
            output.WriteLine($"Would write /{ConfigFile}");
            output.WriteLine($"Would use {settings.Battery} on battery and {settings.Mains} on mains, and set the mode for the current power source now");
            return;
        }

        RequireRoot();
        try
        {
            // Without it the service takes the current power source for a new one, and sets the mode now.
            RootFile.Delete(sysfs, SourceFile);
            RootFile.Write(sysfs, ConfigFile, settings.ToText());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CommandException($"The settings could not be saved: {e.Message}");
        }

        output.WriteLine($"Automatic modes are on: {settings.Battery} on battery, {settings.Mains} on mains.");
        foreach (var problem in ServiceState.Read(sysfs).Problems)
            output.WriteLine(problem);
        if (Read(sysfs).Warning is { } warning)
            output.WriteLine(warning);
        if (ReadSource(sysfs).OnMains is null)
            output.WriteLine("The power source is unknown now, so the power mode is left alone.");
    }

    private void TurnOff(bool dryRun, Sysfs sysfs, TextWriter output)
    {
        if (!sysfs.Exists(ConfigFile))
        {
            output.WriteLine("Automatic modes are already off; nothing to change.");
            return;
        }

        if (dryRun)
        {
            output.WriteLine($"Would remove /{ConfigFile}; the power mode would stay");
            return;
        }

        RequireRoot();
        if (!RootFile.Delete(sysfs, ConfigFile))
            throw new CommandException($"COULD NOT REMOVE /{ConfigFile}.");
        RootFile.Delete(sysfs, SourceFile);
        output.WriteLine($"Automatic modes are off. The power mode stays {PowerMode.Find(sysfs)?.Current ?? "as it is"}.");
    }

    private static void Print(AutoState state, Sysfs sysfs, TextWriter output)
    {
        output.WriteLine($"Automatic modes: {(state.IsOn ? "on" : "off")}");
        if (state.Settings is { } settings)
        {
            output.WriteLine($"On battery:      {settings.Battery}");
            output.WriteLine($"On mains:        {settings.Mains}");
        }

        output.WriteLine($"Power source:    {(state.OnMains is { } onMains ? Name(onMains) : "unknown")}");
        output.WriteLine($"Power mode:      {PowerMode.Find(sysfs)?.Current ?? "unknown"}");
        if (state.Problem is { } problem)
            output.WriteLine(problem);
        if (state.Warning is { } warning)
            output.WriteLine(warning);
    }

    internal static AutoSettings? ReadSettings(Sysfs sysfs) => sysfs.Read(ConfigFile) is { } text ? AutoSettings.Parse(text) : null;

    internal static string Name(bool onMains) => onMains ? "mains" : "battery";

    private void RequireRoot()
    {
        if (!IsRoot)
            throw new CommandException("Changing this needs root; run the same command with sudo. Nothing was changed.");
    }
}
