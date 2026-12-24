using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace LenovoLegionToolkit.Linux.Tests;

/// <summary>
/// Answers like kscreen-doctor 6.7.5. The starting point is its real output for KWin 6.7.5 with two virtual screens, where
/// KWin's virtual backend was patched to call them eDP-1 and HDMI-A-1 and to offer variable refresh rate.
/// The state is a file in the fake laptop, because the window and its commands are separate processes.
/// </summary>
public sealed class FakePlasma(FakeLaptop laptop)
{
    public const string Panel = "eDP-1";
    public const string External = "HDMI-A-1";

    private const string State = "plasma.json";

    /// <summary>Runs before a change; returns true to swallow it, or throws to fail it.</summary>
    public Func<string, bool> Intercept { get; set; } = _ => false;

    /// <summary>Every change that was asked for.</summary>
    public List<string> Changes { get; } = [];

    public string? Display { get; set; } = "wayland-0";
    public string? Desktop { get; set; } = "KDE";
    public bool IsRoot { get; set; }

    public Vrr Vrr => new()
    {
        IsRoot = IsRoot,
        RunProgram = Run,
        Variable = name => name switch { "WAYLAND_DISPLAY" => Display, "XDG_CURRENT_DESKTOP" => Desktop, _ => throw new InvalidOperationException(name) }
    };

    public static FakePlasma Install(FakeLaptop laptop)
    {
        laptop.Put(State, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Desktops", "plasma-6.7.json")));
        laptop.Put($"sys/class/drm/card0-{Panel}/enabled", "enabled");
        laptop.Put("sys/class/drm/card0/device/vendor", "0x8086");
        laptop.Put($"sys/class/drm/card1-{Panel}/enabled", "disabled");
        laptop.Put("sys/class/drm/card1/device/vendor", "0x10de");
        return new(laptop);
    }

    public JsonNode Read() => JsonNode.Parse(laptop.Read(State)!)!;

    public void Edit(string output, Action<JsonObject> change)
    {
        var state = Read();
        change(Output(state, output));
        laptop.Put(State, state.ToJsonString());
    }

    public static JsonObject Output(JsonNode state, string name) => state["outputs"]!.AsArray().Select(o => o!.AsObject()).Single(o => (string)o["name"]! == name);

    /// <summary>Everything except for the policy of the built-in screen, to compare.</summary>
    public string Rest()
    {
        var state = Read();
        Output(state, Panel)["vrrPolicy"] = 0;
        foreach (var output in state["outputs"]!.AsArray())
            output!.AsObject().Remove("priority");
        return state.ToJsonString();
    }

    public int Policy => (int)Output(Read(), Panel)["vrrPolicy"]!;

    /// <summary>What the user does by hand in the display settings.</summary>
    public void SetRate(string output, double hz) =>
        Edit(output, o => o["currentModeId"] = (string)o["modes"]!.AsArray().First(m => (double)m!["refreshRate"]! == hz)!["id"]!);

    /// <summary>kscreen-doctor numbers the priorities from 1 with each change, where KWin may have started at 0.</summary>
    private void Renumber()
    {
        var state = Read();
        var number = 0;
        foreach (var output in state["outputs"]!.AsArray().OrderBy(o => (int)o!["priority"]!).ToArray())
            output!["priority"] = ++number;
        laptop.Put(State, state.ToJsonString());
    }

    private string Run(string program, params string[] args)
    {
        if (program != "kscreen-doctor")
            throw new InvalidOperationException(program);
        if (args is ["--json"])
            return laptop.Read(State) ?? "";

        var change = args.Single();
        Changes.Add(change);
        if (Intercept(change))
            return "";
        if (change.Split('.') is not ["output", var name, "vrrpolicy", var policy])
            throw new InvalidOperationException(change);
        Renumber();
        // The numbers of KScreen::Output::VrrPolicy.
        Edit(name, o => o["vrrPolicy"] = policy switch { "never" => 0, "always" => 1, "automatic" => 2, _ => throw new InvalidOperationException(policy) });
        return "";
    }
}
