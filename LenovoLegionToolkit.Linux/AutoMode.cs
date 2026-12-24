using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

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
/// <param name="OtherTools">Running programs that may change the power mode as well.</param>
public sealed record AutoState(bool IsOn, AutoSettings? Settings, string? Problem, bool? OnMains, IReadOnlyList<string> OtherTools)
{
    public string? Warning => OtherTools.Count == 0 ? null
        : $"{string.Join(" and ", OtherTools)} is running. It, or a desktop that uses it, may also change the power mode when the charger changes; choose the modes in one place only.";
}

/// <summary>
/// One power mode on battery and another on mains, without a daemon: a udev rule starts a short systemd service whenever a
/// power supply reports a change. Only <see cref="Run"/> with "on" creates these files, and "off" removes them all.
/// </summary>
public sealed class AutoMode
{
    public const string ConfigFile = "etc/blackbook/auto.conf";
    public const string UnitFile = "etc/systemd/system/blackbook-auto.service";
    public const string RuleFile = "etc/udev/rules.d/90-blackbook-auto.rules";

    /// <summary>The power source that was handled last. /run is emptied at boot, so that the mode is set once at each start.</summary>
    public const string SourceFile = "run/blackbook/auto-source";

    private const string Service = "blackbook-auto.service";
    private const string Systemctl = "/usr/bin/systemctl";
    private const string Udevadm = "/usr/bin/udevadm";

    // "restart", because a start is ignored while the service still runs, and the last change would be lost. Without a start
    // limit, because a loose plug easily causes more than the 5 starts in 10 seconds that systemd allows. Being stopped for the
    // next start is no failure.
    // Ordered after the sleep targets, which systemd reaches only after waking up, and after the daemons that set a saved
    // profile when they start.
    public const string Unit = $"""
        # Written by "blackbook auto on". "blackbook auto off" removes it.
        [Unit]
        Description=Set the power mode for battery or mains (Blackbook)
        ConditionPathExists=/{ConfigFile}
        After=suspend.target hibernate.target hybrid-sleep.target suspend-then-hibernate.target
        After=power-profiles-daemon.service tuned.service tuned-ppd.service
        StartLimitIntervalSec=0

        [Service]
        Type=oneshot
        ExecStart={Elevation.Tool} auto apply
        SuccessExitStatus=SIGTERM 143
        TimeoutStartSec=60
        SyslogLevel=notice
        LogLevelMax=notice
        ProtectSystem=strict
        ProtectHome=yes
        RuntimeDirectory=blackbook
        RuntimeDirectoryPreserve=yes

        [Install]
        WantedBy=suspend.target hibernate.target hybrid-sleep.target suspend-then-hibernate.target

        """;

    // Not SYSTEMD_WANTS: systemd only acts on it when a device first appears, not at each change. Batteries are included,
    // because USB-C power may show up nowhere else. Scope "Device" marks mice and other peripherals.
    public const string Rule = $$"""
        # Written by "blackbook auto on". "blackbook auto off" removes it.
        SUBSYSTEM=="power_supply", ACTION=="add|change", ENV{POWER_SUPPLY_SCOPE}!="Device", RUN+="{{Systemctl}} --no-block restart {{Service}}"
        SUBSYSTEM=="platform-profile", ACTION=="add", RUN+="{{Systemctl}} --no-block restart {{Service}}"

        """;

    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    /// <summary>How long a power source must stay the same before the mode follows it.</summary>
    public static readonly TimeSpan Settled = TimeSpan.FromSeconds(2);

    /// <summary>The same when only the battery says that it is charging, which it may still do shortly after the charger is gone.</summary>
    public static readonly TimeSpan SettledWhenDoubtful = TimeSpan.FromSeconds(10);

    public bool IsRoot { get; init; } = Environment.IsPrivilegedProcess;

    /// <summary>Why the installed tool must not run as root, or null; tests replace it.</summary>
    public Func<string?> ToolRefusal { get; init; } = () => Elevation.ToolRefusal(Elevation.Tool);

    /// <summary>Runs a system program and returns what went wrong, or null; tests replace it.</summary>
    public Func<string[], string?> Execute { get; init; } = Start;

    public Action<TimeSpan> Wait { get; init; } = Thread.Sleep;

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
            // The service.
            case ["apply"] when !dryRun:
                Follow(sysfs, output);
                return 0;
            // For install.sh: brings the files up to date with this version, without touching the choice or the mode.
            case ["update"] when !dryRun:
                if (sysfs.Exists(ConfigFile))
                {
                    RequireRoot();
                    Install(sysfs, null);
                    output.WriteLine("Automatic power modes stay on.");
                }
                return 0;
            default:
                return null;
        }
    }

    public static AutoState Read(Sysfs sysfs)
    {
        var (onMains, _) = ReadSource(sysfs);
        var tools = Doctor.PowerTools(sysfs);
        if (!sysfs.Exists(ConfigFile))
            return new(false, null, null, onMains, tools);

        var settings = ReadSettings(sysfs);
        var problem = settings is null ? $"/{ConfigFile} cannot be read or holds unknown settings; turn automatic modes on again."
            : sysfs.Read(UnitFile) != Unit.Trim() || sysfs.Read(RuleFile) != Rule.Trim() ? "The files that start it are missing or changed; turn automatic modes on again."
            : PowerMode.Find(sysfs) is { } mode && new[] { settings.Battery, settings.Mains }.FirstOrDefault(m => !Choices(mode).Contains(m)) is { } gone
                ? $"This laptop does not offer the mode \"{gone}\" now, so it will not be set."
            : null;
        return new(true, settings, problem, onMains, tools);
    }

    /// <summary>The modes that can be chosen: "custom" is useless without the limits, which are not set here.</summary>
    public static IEnumerable<string> Choices(PowerMode mode) => mode.Choices.Where(c => c != PowerMode.Custom);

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
        var choices = Choices(mode).ToArray();
        var settings = Defaults(choices);
        foreach (var requested in requests.GroupBy(r => r.Split('=')[0], r => r[(r.IndexOf('=') + 1)..]))
        {
            if (requested.Count() > 1)
                throw new CommandException($"{requested.Key}: given more than once. Nothing was changed.");
            settings = requested.Key == "battery" ? settings with { Battery = requested.Single() } : settings with { Mains = requested.Single() };
        }

        foreach (var name in new[] { settings.Battery, settings.Mains })
        {
            if (name == PowerMode.Custom)
                throw new CommandException("\"custom\" cannot be set automatically, because its limits would be missing. Nothing was changed.");
            if (!choices.Contains(name))
                throw new CommandException($"Power mode \"{name}\" is not offered. Choices: {string.Join(", ", choices)}. Nothing was changed.");
        }

        return settings;
    }

    private void TurnOn(AutoSettings settings, bool dryRun, Sysfs sysfs, TextWriter output)
    {
        if (!sysfs.DirectoryExists("run/systemd/system") || !sysfs.Exists(Systemctl[1..]) || !sysfs.Exists(Udevadm[1..]))
            throw new CommandException("Automatic modes need systemd and udev, and this system does not run them. Nothing was changed.");
        if (ToolRefusal() is { } refusal)
            throw new CommandException($"{refusal} Nothing was changed.");

        if (dryRun)
        {
            output.WriteLine($"Would write /{ConfigFile}, /{UnitFile} and /{RuleFile}");
            output.WriteLine($"Would use {settings.Battery} on battery and {settings.Mains} on mains, and set the mode for the current power source now");
            return;
        }

        RequireRoot();
        Install(sysfs, settings);
        output.WriteLine($"Automatic modes are on: {settings.Battery} on battery, {settings.Mains} on mains.");
        if (Read(sysfs).Warning is { } warning)
            output.WriteLine(warning);
        try
        {
            if (ReadSource(sysfs).OnMains is { } onMains)
                Apply(onMains, settings, sysfs, output);
            else
                output.WriteLine("The power source is unknown now, so the power mode was left alone.");
        }
        catch (CommandException e)
        {
            throw new CommandException($"The mode was not set now: {e.Message}");
        }
    }

    /// <param name="settings">Null keeps the saved ones.</param>
    private void Install(Sysfs sysfs, AutoSettings? settings)
    {
        try
        {
            if (settings is not null)
                Write(sysfs, ConfigFile, settings.ToText());
            Write(sysfs, UnitFile, Unit);
            Require(Systemctl, "daemon-reload");
            Require(Systemctl, "enable", Service);
            // Last, because it is what starts the service.
            Write(sysfs, RuleFile, Rule);
            Require(Udevadm, "control", "--reload");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CommandException)
        {
            var left = Remove(sysfs);
            throw new CommandException($"Automatic modes could not be set up: {e.Message.TrimEnd('.')}. "
                + (left.Count == 0 ? "They are off now." : $"COULD NOT REMOVE {string.Join(", ", left)}."));
        }

        void Require(params string[] command)
        {
            if (Execute(command) is { } error)
                throw new CommandException($"{string.Join(' ', command)}: {error}");
        }
    }

    private void TurnOff(bool dryRun, Sysfs sysfs, TextWriter output)
    {
        var files = new[] { RuleFile, UnitFile, ConfigFile }.Where(sysfs.Exists).ToArray();
        if (files.Length == 0)
        {
            output.WriteLine("Automatic modes are already off; nothing to change.");
            return;
        }

        if (dryRun)
        {
            output.WriteLine($"Would remove {string.Join(", ", files.Select(f => $"/{f}"))}; the power mode would stay");
            return;
        }

        RequireRoot();
        if (Remove(sysfs) is { Count: > 0 } left)
            throw new CommandException($"COULD NOT REMOVE {string.Join(", ", left)}.");
        output.WriteLine($"Automatic modes are off. The power mode stays {PowerMode.Find(sysfs)?.Current ?? "as it is"}.");
    }

    /// <summary>Returns the files that are still there.</summary>
    private IReadOnlyList<string> Remove(Sysfs sysfs)
    {
        // The rule first, so that nothing starts the service again. What remains counts, so errors of the programs do not.
        Delete(RuleFile);
        Execute([Udevadm, "control", "--reload"]);
        Execute([Systemctl, "disable", "--now", Service]);
        Delete(UnitFile);
        Delete(ConfigFile);
        Delete(SourceFile);
        Execute([Systemctl, "daemon-reload"]);
        try
        {
            Directory.Delete(Path.GetDirectoryName(sysfs.FullPath(ConfigFile))!);
        }
        catch (IOException) { } // Missing, or it holds files of the user.

        return new[] { RuleFile, UnitFile, ConfigFile }.Where(sysfs.Exists).Select(f => $"/{f}").ToArray();

        void Delete(string file)
        {
            try
            {
                File.Delete(sysfs.FullPath(file));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Reported above when it matters.
        }
    }

    private void Follow(Sysfs sysfs, TextWriter output)
    {
        if (!sysfs.Exists(ConfigFile))
            return;
        var settings = ReadSettings(sysfs) ?? throw new CommandException($"/{ConfigFile} cannot be read or holds unknown settings, so the power mode was left alone.");
        if (WaitForSource(sysfs) is not { } onMains)
            output.WriteLine("The power source is unknown, so the power mode was left alone.");
        else if (HandledSource(sysfs) != Name(onMains))
            Apply(onMains, settings, sysfs, output);
    }

    /// <summary>Every new event starts the service again, so this only has to outlast a loose plug and late readings.</summary>
    private bool? WaitForSource(Sysfs sysfs)
    {
        var last = ReadSource(sysfs);
        for (var waited = TimeSpan.Zero; waited < (last.Doubtful ? SettledWhenDoubtful : Settled); waited += Interval)
        {
            // Most events only report a new battery percentage.
            if (last is { OnMains: { } onMains, Doubtful: false } && HandledSource(sysfs) == Name(onMains))
                break;
            Wait(Interval);
            var next = ReadSource(sysfs);
            if (next != last)
                waited = TimeSpan.Zero;
            last = next;
        }

        return last.OnMains;
    }

    private static void Apply(bool onMains, AutoSettings settings, Sysfs sysfs, TextWriter output)
    {
        var mode = PowerMode.Find(sysfs) ?? throw new CommandException($"The power mode is {PowerMode.Unavailable}.");
        var name = settings.For(onMains);
        if (!Choices(mode).Contains(name))
            throw new CommandException($"Power mode \"{name}\" cannot be set automatically. Choices: {string.Join(", ", Choices(mode))}.");

        if (mode.Current == PowerMode.Custom)
        {
            output.WriteLine($"On {Name(onMains)}: the power mode is \"custom\" and stays, because the firmware would drop its limits.");
        }
        else
        {
            var change = mode.Set(name);
            if (change.Previous != name)
                Changes.Apply(sysfs, [change]);
            output.WriteLine($"On {Name(onMains)}: " + (change.Previous == name ? $"the power mode already is {name}." : $"set {change}"));
        }

        try
        {
            Write(sysfs, SourceFile, Name(onMains));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CommandException($"Cannot remember the power source: {e.Message}");
        }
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

    private static AutoSettings? ReadSettings(Sysfs sysfs) => sysfs.Read(ConfigFile) is { } text ? AutoSettings.Parse(text) : null;

    private static string Name(bool onMains) => onMains ? "mains" : "battery";

    private void RequireRoot()
    {
        if (!IsRoot)
            throw new CommandException("Changing this needs root; run the same command with sudo. Nothing was changed.");
    }

#pragma warning disable CA1416 // This program only runs on Linux.
    // In one step, so that a power cut leaves no half file. Readable for everyone, whatever the umask of root is.
    private static void Write(Sysfs sysfs, string path, string text)
    {
        const UnixFileMode file = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        const UnixFileMode folder = file | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

        var target = sysfs.FullPath(path);
        var parent = Path.GetDirectoryName(target)!;
        if (!Directory.Exists(parent))
        {
            Directory.CreateDirectory(parent);
            File.SetUnixFileMode(parent, folder);
        }

        File.WriteAllText($"{target}.new", text);
        File.SetUnixFileMode($"{target}.new", file);
        File.Move($"{target}.new", target, true);
    }
#pragma warning restore CA1416

    private static string? Start(string[] command)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(command[0], command[1..]) { UseShellExecute = false, RedirectStandardError = true })!;
            var error = process.StandardError.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 ? null : error.Length > 0 ? error : $"exit code {process.ExitCode}";
        }
        catch (Win32Exception e)
        {
            return e.Message;
        }
    }
}
