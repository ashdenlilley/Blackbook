using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace LenovoLegionToolkit.Linux;

/// <summary>The built-in screen as KWin reports it.</summary>
/// <param name="Rate">In Hz.</param>
/// <param name="HighestRate">Offered at the current resolution, in Hz.</param>
/// <param name="IsSupported">Whether KWin offers variable refresh rate, which takes both the screen and its driver.</param>
/// <param name="Policy">One of <see cref="Vrr.Policies"/>; null means that it is unknown.</param>
/// <param name="Rest">Everything about all screens that a new policy must not change.</param>
/// <param name="Gpu">The maker of the GPU that drives the screen, or null when that is unknown.</param>
public sealed record VrrScreen(string Name, int Width, int Height, double Rate, double HighestRate, bool IsSupported, string? Policy, string Rest, string? Gpu)
{
    // 59.94 and 60 are different rates, but 239.998 is only a way to write 240.
    private const double Tolerance = 0.5;

    public string RateText => Text(Rate);

    /// <summary>Set when the screen runs below its highest rate, which also limits variable refresh rate.</summary>
    public string? RateNote => HighestRate - Rate < Tolerance ? null
        : $"This is below the highest rate, {Text(HighestRate)}, and variable refresh rate never goes above the rate that is set. Change it in System Settings under Display & Monitor.";

    public string SupportText => IsSupported ? "supported by the screen and its driver" : "not supported: KWin reports that the screen or its driver does not offer it";

    public string PolicyText => Policy switch
    {
        _ when !IsSupported => "none",
        Vrr.Never => "never: the refresh rate is fixed",
        Vrr.Automatic => "automatic: varies while the active window is full screen",
        Vrr.Always => "always: varies on the desktop too",
        _ => "unknown"
    };

    private static string Text(double hz) => $"{hz.ToString("0.##", CultureInfo.InvariantCulture)} Hz";
}

/// <summary>What the window shows.</summary>
/// <param name="Problem">Why the screen cannot be read, or null.</param>
public sealed record VrrReading(VrrScreen? Screen, string? Problem);

/// <summary>
/// The variable refresh rate policy of the built-in screen in KDE Plasma on Wayland. All of it runs as the user, because
/// the screens belong to the user's session. kscreen-doctor sends KWin only what changed, so nothing else is touched.
/// </summary>
public sealed class Vrr
{
    public const string Never = "never";
    public const string Automatic = "automatic";
    public const string Always = "always";

    /// <summary>In the order of KScreen::Output::VrrPolicy.</summary>
    public static readonly IReadOnlyList<string> Policies = [Never, Always, Automatic];

    private const string Tool = "kscreen-doctor";
    private const int PanelType = 7; // KScreen::Output::Panel
    private const int ReadBackAttempts = 20;
    private const string Unchanged = " Nothing was changed.";

    // Brightness and the like are left out: Plasma may change them by itself at any time.
    private static readonly string[] Kept = ["enabled", "pos", "scale", "rotation", "replicationSource", "overscan", "rgbRange", "hdr", "wcg", "maxBpc"];

    /// <summary>Runs a program as the user and returns its output, or throws.</summary>
    public delegate string Runner(string program, params string[] args);

    public bool IsRoot { get; init; } = Environment.IsPrivilegedProcess;
    public Runner RunProgram { get; init; } = Execute;
    public Func<string, string?> Variable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>Returns null when the usage is wrong.</summary>
    public int? Run(string[] args, bool dryRun, Sysfs sysfs, TextWriter output)
    {
        if (IsRoot)
            throw new CommandException("Do not run this with sudo or as root: the screen settings belong to your own desktop session." + Unchanged);

        switch (args)
        {
            case [] when !dryRun:
                Print(ReadScreen(sysfs), output);
                return 0;
            case [var policy] when Policies.Contains(policy):
                Set(policy, dryRun, sysfs, output);
                return 0;
            default:
                return null;
        }
    }

    public VrrReading Read(Sysfs sysfs)
    {
        try
        {
            return new(ReadScreen(sysfs), null);
        }
        catch (CommandException e)
        {
            return new(null, e.Message.Replace(Unchanged, ""));
        }
    }

    private static void Print(VrrScreen screen, TextWriter output)
    {
        output.WriteLine($"Built-in screen:        {screen.Name}, {screen.Width}x{screen.Height}, driven by {screen.Gpu ?? "an unknown GPU"}");
        output.WriteLine($"Refresh rate:           {screen.RateText}");
        if (screen.RateNote is { } note)
            output.WriteLine($"                        {note}");
        output.WriteLine($"Variable refresh rate:  {screen.SupportText}");
        output.WriteLine($"Policy:                 {screen.PolicyText}");
    }

    private void Set(string policy, bool dryRun, Sysfs sysfs, TextWriter output)
    {
        var before = ReadScreen(sysfs);
        if (!before.IsSupported)
            throw new CommandException($"Variable refresh rate of {before.Name} is {before.SupportText}." + Unchanged);
        if (before.Policy is null)
            throw new CommandException("KWin reports a policy that Blackbook does not know, so there would be no way back." + Unchanged);
        if (before.Policy == policy)
        {
            output.WriteLine($"{before.Name} is already set to {policy}.");
            return;
        }

        if (!dryRun)
            Apply(before, policy, sysfs);
        output.WriteLine($"{(dryRun ? "Would set" : "Set")} variable refresh rate of {before.Name}: {before.Policy} -> {policy}");
    }

    /// <summary>Sets the policy and reads it back, or puts the previous one back and throws.</summary>
    private void Apply(VrrScreen before, string policy, Sysfs sysfs)
    {
        var problem = Try(policy, before.Rest);
        if (problem is null)
            return;

        throw new CommandException(Try(before.Policy!, rest: null) is null
            ? $"{problem} The previous policy ({before.Policy}) was restored."
            : $"{problem} COULD NOT RESTORE the previous policy ({before.Policy}); check the display settings of Plasma.");

        // Null for the rest means that only the policy counts.
        string? Try(string wanted, string? rest)
        {
            VrrScreen? now = null;
            try
            {
                // It can end with 0 although nothing was set, so only reading back tells.
                RunProgram(Tool, $"output.{before.Name}.vrrpolicy.{wanted}");
                for (var attempt = 0; attempt < ReadBackAttempts; attempt++)
                {
                    now = ReadScreen(sysfs);
                    if (now.Policy == wanted && (rest is null || now.Rest == rest))
                        return null;
                    Thread.Sleep(50);
                }
            }
            catch (CommandException e)
            {
                return e.Message.Replace(Unchanged, "");
            }

            return now!.Policy != wanted ? $"KWin did not take the policy {wanted}." : "Something else about the screens changed at the same time; check the display settings of Plasma.";
        }
    }

    private VrrScreen ReadScreen(Sysfs sysfs)
    {
        CheckDesktop();
        try
        {
            using var answer = JsonDocument.Parse(RunProgram(Tool, "--json"));
            var outputs = answer.RootElement.GetProperty("outputs").EnumerateArray().Where(o => o.GetProperty("connected").GetBoolean()).ToArray();
            var panels = outputs.Where(o => o.GetProperty("type").GetInt32() == PanelType).ToArray();
            if (panels.Length != 1)
                throw new CommandException($"KWin reports {(panels.Length == 0 ? "no built-in screen" : "more than one built-in screen, so it is unclear which one is meant")}." + Unchanged);

            var panel = panels[0];
            if (!panel.GetProperty("enabled").GetBoolean())
                throw new CommandException("The built-in screen is off." + Unchanged);

            var name = Name(panel)!;
            var current = CurrentMode(panel)!.Value;
            var highest = panel.GetProperty("modes").EnumerateArray().Where(m => Size(m) == Size(current)).Max(Rate);

            // kscreen-doctor leaves the policy out when KWin does not report the capability.
            var supported = panel.TryGetProperty("vrrPolicy", out var number);
            var policy = supported && number.TryGetInt32(out var index) ? Policies.ElementAtOrDefault(index) : null;
            var rest = string.Join('\n', outputs.Select(o => Describe(o, isPanel: Name(o) == name))
                // kscreen-doctor renumbers the priorities with its first change, but keeps their order.
                .Append($"order {string.Join(' ', outputs.OrderBy(o => o.GetProperty("priority").GetInt32()).Select(Name))}"));
            return new(name, Size(current).Width, Size(current).Height, Rate(current), highest, supported, policy, rest, FindGpu(sysfs, name));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new CommandException("The answer of kscreen-doctor cannot be read; this version of Plasma may be too old or too new." + Unchanged);
        }
    }

    private void CheckDesktop()
    {
        var isWayland = Variable("WAYLAND_DISPLAY") is { Length: > 0 };
        if (isWayland && Variable("XDG_CURRENT_DESKTOP")?.Split(':').Contains("KDE") == true)
            return;

        throw new CommandException((Variable("XDG_CURRENT_DESKTOP") switch
        {
            null or "" => "No desktop session was found. This works in a terminal or window inside KDE Plasma on Wayland, not over SSH.",
            var desktop when desktop.Split(':').Contains("KDE") => "KDE Plasma is only supported on Wayland. Choose the Wayland session when you log in.",
            var desktop => $"This desktop ({desktop}) is not supported; only KDE Plasma on Wayland is."
        }) + Unchanged);
    }

    /// <summary>The rate counts for every screen, the policy only for the others. The numbers of modes are left out, as they can differ from run to run.</summary>
    private static string Describe(JsonElement output, bool isPanel) => string.Join(' ', (isPanel ? Kept : [.. Kept, "vrrPolicy"])
        .Select(k => output.TryGetProperty(k, out var value) ? $"{k}={value.GetRawText()}" : k)
        .Prepend(CurrentMode(output) is { } mode ? $"{Size(mode)} {Rate(mode)}" : "off")
        .Prepend(Name(output)));

    private static string? Name(JsonElement output) => output.GetProperty("name").GetString();

    private static JsonElement? CurrentMode(JsonElement output) =>
        output.GetProperty("modes").EnumerateArray().Where(m => m.GetProperty("id").GetString() == output.GetProperty("currentModeId").GetString()).Cast<JsonElement?>().SingleOrDefault();

    private static double Rate(JsonElement mode) => mode.GetProperty("refreshRate").GetDouble();

    private static (int Width, int Height) Size(JsonElement mode) =>
        (mode.GetProperty("size").GetProperty("width").GetInt32(), mode.GetProperty("size").GetProperty("height").GetInt32());

    /// <summary>With a graphics switch both GPUs can have a connector of this name, and only one of them is in use.</summary>
    private static string? FindGpu(Sysfs sysfs, string name)
    {
        var connectors = sysfs.Directories("sys/class/drm").Where(d => d.EndsWith($"-{name}", StringComparison.Ordinal) && sysfs.Read($"{d}/enabled") == "enabled").ToArray();
        return connectors.Length != 1 ? null : sysfs.Read($"{connectors[0][..^(name.Length + 1)]}/device/vendor") switch
        {
            "0x8086" => "the Intel GPU",
            "0x10de" => "the NVIDIA GPU",
            _ => null
        };
    }

    private static string Execute(string program, params string[] args)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(20)))
            {
                process.Kill();
                throw new CommandException($"{program} did not answer.");
            }

            return process.ExitCode == 0 ? output.Result : throw new CommandException($"{program} failed: {error.Result.Trim()}");
        }
        catch (Win32Exception)
        {
            throw new CommandException($"{program} is not installed. It belongs to KDE Plasma; on Kubuntu run \"sudo apt install libkscreen-bin\"." + Unchanged);
        }
    }
}
