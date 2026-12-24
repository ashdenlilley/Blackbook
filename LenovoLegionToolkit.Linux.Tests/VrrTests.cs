using System;
using System.IO;
using System.Text.Json.Nodes;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

public sealed class VrrTests : IDisposable
{
    private readonly FakeLaptop _laptop = new();
    private readonly FakePlasma _plasma;

    public VrrTests() => _plasma = FakePlasma.Install(_laptop);

    public void Dispose() => _laptop.Dispose();

    [Fact]
    public void ShowsWhatKWinReports()
    {
        var (exitCode, output, _) = Run("vrr");

        Assert.Equal(0, exitCode);
        Assert.Contains("eDP-1, 2560x1600, driven by the Intel GPU", output);
        Assert.Matches(@"Refresh rate: +240 Hz\s", output);
        Assert.Contains("supported by the screen and its driver", output);
        Assert.Contains("never: the refresh rate is fixed", output);
        Assert.DoesNotContain("below", output);
        Assert.Empty(_plasma.Changes);
    }

    [Theory]
    [InlineData("always", 1)]
    [InlineData("automatic", 2)]
    public void ChangesOnlyThePolicyOfTheBuiltInScreen(string policy, int number)
    {
        var rest = _plasma.Rest();

        var (exitCode, output, _) = Run("vrr", policy);

        Assert.Equal(0, exitCode);
        Assert.Contains($"Set variable refresh rate of eDP-1: never -> {policy}", output);
        Assert.Equal([$"output.eDP-1.vrrpolicy.{policy}"], _plasma.Changes);
        Assert.Equal(number, _plasma.Policy);
        Assert.Equal(rest, _plasma.Rest());
        Assert.Contains($"{policy}: varies", Run("vrr").Output);

        Assert.Equal(0, Run("vrr", "never").ExitCode);
        Assert.Equal(0, _plasma.Policy);
    }

    [Fact]
    public void ChangesNothingWhenItIsSetAlready()
    {
        Assert.Contains("already set to never", Run("vrr", "never").Output);
        Assert.Empty(_plasma.Changes);
    }

    [Fact]
    public void OnlyShowsAChangeOnDryRun()
    {
        var (exitCode, output, _) = Run("vrr", "always", "--dry-run");

        Assert.Equal(0, exitCode);
        Assert.Contains("Would set", output);
        Assert.Empty(_plasma.Changes);
    }

    [Fact]
    public void SaysWhenTheRateIsBelowTheHighest()
    {
        _plasma.SetRate(FakePlasma.Panel, 165);

        var output = Run("vrr").Output;

        Assert.Contains("165 Hz", output);
        Assert.Contains("below the highest rate, 240 Hz", output);
    }

    [Fact]
    public void RefusesAScreenWithoutSupport()
    {
        _plasma.Edit(FakePlasma.Panel, o => o.Remove("vrrPolicy"));

        var (_, shown, _) = Run("vrr");
        Assert.Contains("not supported", shown);
        Assert.Matches(@"Policy: +none\s", shown);
        Refuses("not supported");
    }

    [Fact]
    public void ShowsAnUnknownPolicyAsUnknown()
    {
        _plasma.Edit(FakePlasma.Panel, o => o["vrrPolicy"] = 7);

        Assert.Matches(@"Policy: +unknown\s", Run("vrr").Output);
        Refuses("does not know");
    }

    [Theory]
    [InlineData("enabled", "enabled")]
    [InlineData("disabled", "disabled")]
    public void DoesNotGuessTheGpu(string first, string second)
    {
        _laptop.Put("sys/class/drm/card0-eDP-1/enabled", first);
        _laptop.Put("sys/class/drm/card1-eDP-1/enabled", second);

        Assert.Contains("driven by an unknown GPU", Run("vrr").Output);
    }

    [Theory]
    [InlineData("ubuntu:GNOME", "wayland-0", "(ubuntu:GNOME) is not supported")]
    [InlineData("sway", "wayland-1", "(sway) is not supported")]
    [InlineData("KDE", null, "only supported on Wayland")]
    [InlineData(null, null, "No desktop session")]
    public void RefusesOtherDesktops(string? desktop, string? display, string reason)
    {
        _plasma.Desktop = desktop;
        _plasma.Display = display;

        Assert.Equal(1, Run("vrr").ExitCode);
        Refuses(reason);
    }

    [Fact]
    public void RefusesRoot()
    {
        _plasma.IsRoot = true;

        Assert.Equal(1, Run("vrr").ExitCode);
        Refuses("as root");
        Assert.NotNull(Elevation.Refusal(["vrr", "always"], "1000"));
    }

    [Theory]
    [InlineData("connected", false, "no built-in screen")]
    [InlineData("enabled", false, "is off")]
    [InlineData("type", 3, "no built-in screen")]
    [InlineData("modes", "?", "cannot be read")]
    public void RefusesWhenTheBuiltInScreenIsNotClear(string key, object value, string reason)
    {
        _plasma.Edit(FakePlasma.Panel, o => o[key] = JsonValue.Create(value));

        Refuses(reason);
    }

    [Fact]
    public void RefusesTwoBuiltInScreens()
    {
        _plasma.Edit(FakePlasma.External, o => o["type"] = 7);

        Refuses("more than one");
    }

    [Fact]
    public void ReportsWhenKWinDoesNotTakeThePolicy()
    {
        _plasma.Intercept = _ => true; // kscreen-doctor still ends with 0.

        var (exitCode, _, error) = Run("vrr", "always");

        Assert.Equal(1, exitCode);
        Assert.Contains("did not take the policy always. The previous policy (never) was restored.", error);
    }

    [Fact]
    public void GoesBackWhenSomethingElseChanged()
    {
        _plasma.Intercept = change =>
        {
            if (change.EndsWith("always"))
                _plasma.SetRate(FakePlasma.External, 60.5);
            return false;
        };
        _plasma.Edit(FakePlasma.External, o => o["modes"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "99", ["name"] = "x", ["refreshRate"] = 60.5, ["size"] = new JsonObject { ["width"] = 2560, ["height"] = 1600 }
        }));

        var (exitCode, _, error) = Run("vrr", "always");

        Assert.Equal(1, exitCode);
        Assert.Contains("Something else", error);
        Assert.Contains("The previous policy (never) was restored.", error);
        Assert.Equal(0, _plasma.Policy);
    }

    [Fact]
    public void NoticesAnotherMainScreen()
    {
        _plasma.Intercept = change =>
        {
            if (change.EndsWith("always"))
                _plasma.Edit(FakePlasma.External, o => o["priority"] = -1);
            return false;
        };

        Assert.Contains("Something else", Run("vrr", "always").Error);
    }

    [Fact]
    public void SaysWhenThePreviousPolicyCannotBeRestored()
    {
        _plasma.Intercept = change =>
        {
            _plasma.Edit(FakePlasma.Panel, o => o["vrrPolicy"] = 2);
            throw new CommandException("kscreen-doctor failed: broken");
        };

        var (exitCode, _, error) = Run("vrr", "always");

        Assert.Equal(1, exitCode);
        Assert.Contains("COULD NOT RESTORE", error);
    }

    [Theory]
    [InlineData("on")]
    [InlineData("always", "never")]
    [InlineData("--dry-run")]
    public void RefusesWrongUsage(params string[] args)
    {
        Assert.Equal(2, Run(["vrr", .. args]).ExitCode);
        Assert.Empty(_plasma.Changes);
    }

    private void Refuses(string reason)
    {
        var (exitCode, _, error) = Run("vrr", "always");

        Assert.Equal(1, exitCode);
        Assert.Contains(reason, error);
        Assert.Contains("Nothing was changed.", error);
        Assert.Empty(_plasma.Changes);
    }

    private (int ExitCode, string Output, string Error) Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = Program.Run(args, _laptop, output, error, vrr: _plasma.Vrr);
        return (exitCode, output.ToString(), error.ToString());
    }
}
