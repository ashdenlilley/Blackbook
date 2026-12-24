using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

public sealed class AutoModeTests : IDisposable
{
    private const string Mains = "sys/class/power_supply/ADP0/online";
    private const string Status = $"{FakeLaptop.Battery}/status";
    private const string UsbC = "sys/class/power_supply/ucsi-source-psy-USBC000:001";

    private readonly FakeLaptop _laptop = FakeLaptop.Full("balanced");
    private readonly List<string> _executed = [];
    private TimeSpan _waited;
    private Action<TimeSpan> _whileWaiting = _ => { };
    private Func<string[], string?> _execute = _ => null;
    private bool _isRoot = true;
    private string? _toolRefusal;

    public AutoModeTests() => _laptop.PutSystemd();

    public void Dispose() => _laptop.Dispose();

    [Fact]
    public void IsOffUntilTurnedOn()
    {
        Assert.Contains("Automatic modes: off", Expect(0, "auto"));
        Expect(0, "auto", "apply");
        Expect(0, "auto", "update");

        Assert.Empty(_laptop.Writes);
        Assert.Empty(Files());
        Assert.Empty(_executed);
    }

    [Fact]
    public void TurningOnSetsTheModeNowAndOffLeavesNothingBehind()
    {
        Assert.Contains("low-power on battery, performance on mains", Expect(0, "auto", "on"));

        Assert.Equal(["profile=low-power"], _laptop.Writes);
        Assert.Equal([AutoMode.ConfigFile, AutoMode.UnitFile, AutoMode.RuleFile, AutoMode.SourceFile], Files());
        Assert.Contains("/usr/bin/systemctl enable blackbook-auto.service", _executed);
        Assert.Equal("/usr/bin/udevadm control --reload", _executed[^1]);
        Assert.Matches("(?s)on\nOn battery: +low-power\nOn mains: +performance\nPower source: +battery\n", Expect(0, "auto"));

        Expect(0, "auto", "off");
        Assert.Empty(Files());
        Assert.False(_laptop.DirectoryExists("etc/blackbook"));
        Assert.Contains("/usr/bin/systemctl disable --now blackbook-auto.service", _executed);
        Assert.Equal("low-power", Mode);
        Assert.Contains("already off", Expect(0, "auto", "off"));
    }

    [Theory]
    [InlineData("battery=custom", "cannot be set automatically")]
    [InlineData("mains=max-power", "not offered")]
    [InlineData("mains=", "not offered")]
    [InlineData("mains=balanced mains=performance", "more than once")]
    public void RefusesModes(string modes, string reason)
    {
        Assert.Contains(reason, Expect(1, ["auto", "on", .. modes.Split(' ')]));
        Assert.Empty(Files());
        Assert.Empty(_laptop.Writes);
    }

    [Fact]
    public void MaxPowerNeedsToBeNamed()
    {
        _laptop.Put($"{FakeLaptop.Profile}/choices", "low-power balanced balanced-performance performance max-power custom");
        Assert.Contains("performance on mains", Expect(0, "auto", "on"));
        Assert.Contains("max-power on mains", Expect(0, "auto", "on", "mains=max-power"));

        // Before Linux 6.19 the Extreme mode has the name "performance".
        _laptop.Put($"{FakeLaptop.Profile}/choices", "low-power balanced balanced-performance performance custom");
        Assert.Contains(", balanced-performance on mains", Expect(0, "auto", "on"));
    }

    [Fact]
    public void ChecksTheSystemBeforeTheFirstFile()
    {
        _isRoot = false;
        Assert.Contains("needs root", Expect(1, "auto", "on"));
        _isRoot = true;
        _toolRefusal = "Blackbook is not installed.";
        Assert.Contains("not installed", Expect(1, "auto", "on"));
        _toolRefusal = null;
        _laptop.Remove("run/systemd/system");
        Assert.Contains("need systemd", Expect(1, "auto", "on"));

        Assert.Empty(Files());
        Assert.Empty(_executed);
        Assert.Empty(_laptop.Writes);
    }

    [Fact]
    public void DryRunChangesNothing()
    {
        _isRoot = false;
        Assert.Contains("Would use low-power on battery", Expect(0, "auto", "on", "--dry-run"));
        Assert.Contains("already off", Expect(0, "auto", "off", "--dry-run"));
        Assert.Empty(Files());

        _isRoot = true;
        Expect(0, "auto", "on");
        var files = Files();
        Assert.Contains("Would remove", Expect(0, "auto", "off", "--dry-run"));
        Assert.Equal(files, Files());
    }

    [Theory]
    [InlineData("systemctl enable")]
    [InlineData("udevadm control")]
    public void LeavesNothingBehindWhenTheSetupFails(string failing)
    {
        _execute = command => string.Join(' ', command).Contains(failing) ? "Access denied" : null;

        Assert.Contains("Access denied. They are off now.", Expect(1, "auto", "on"));

        Assert.Empty(Files());
        Assert.Empty(_laptop.Writes);
    }

    [Fact]
    public void FollowsTheCharger()
    {
        Expect(0, "auto", "on");
        Plug(true);
        Assert.Contains("On mains: set power mode: low-power -> performance", Expect(0, "auto", "apply"));
        Assert.Equal(AutoMode.Settled, _waited);
        Plug(false);
        Expect(0, "auto", "apply");

        Assert.Equal(["profile=low-power", "profile=performance", "profile=low-power"], _laptop.Writes);
    }

    [Fact]
    public void KeepsAModeChosenByHandUntilTheNextRealChange()
    {
        Expect(0, "auto", "on");
        _laptop.Put($"{FakeLaptop.Profile}/profile", "performance");

        // A new battery percentage, a duplicate event or waking up.
        Assert.Equal("", Expect(0, "auto", "apply"));
        Assert.Equal(TimeSpan.Zero, _waited);
        Assert.Equal("performance", Mode);

        Plug(true);
        Expect(0, "auto", "apply");
        Plug(false);
        Expect(0, "auto", "apply");
        Assert.Equal("low-power", Mode);
    }

    [Fact]
    public void SetsTheModeOnceAfterEachStart()
    {
        Expect(0, "auto", "on");
        _laptop.Put($"{FakeLaptop.Profile}/profile", "performance");
        _laptop.Remove("run/blackbook");

        Expect(0, "auto", "apply");

        Assert.Equal("low-power", Mode);
    }

    [Fact]
    public void IgnoresALoosePlug()
    {
        Expect(0, "auto", "on");
        Plug(true);
        _whileWaiting = waited => Plug(waited < TimeSpan.FromSeconds(5) && waited.TotalMilliseconds % 500 == 0);

        Assert.Equal("", Expect(0, "auto", "apply"));

        Assert.Equal(["profile=low-power"], _laptop.Writes);
    }

    [Fact]
    public void LeavesTheModeAloneWhenThePowerSourceIsUnknown()
    {
        Expect(0, "auto", "on");
        _laptop.Put($"{FakeLaptop.Profile}/profile", "balanced");
        _laptop.Remove(Mains);
        _laptop.Put(Status, "Unknown");

        Assert.Contains("unknown", Expect(0, "auto", "apply"));
        Assert.Contains("unknown", Expect(0, "auto"));

        Assert.Equal("balanced", Mode);
        Assert.Equal("battery", AutoMode.HandledSource(_laptop));
    }

    [Theory]
    [InlineData("1", "Discharging", null, true, false)] // A heavy load, plugged in.
    [InlineData("0", "Discharging", "0", false, false)]
    [InlineData("0", "Discharging", "1", true, false)]
    [InlineData("0", "Charging", "0", true, true)]
    [InlineData("0", "Unknown", null, false, false)]
    [InlineData(null, "Charging", null, true, false)]
    [InlineData(null, "Discharging", null, false, false)]
    [InlineData(null, "Unknown", null, null, false)]
    public void ReadsThePowerSource(string? mains, string battery, string? usb, bool? expected, bool doubtful)
    {
        _laptop.Put(Status, battery);
        if (mains is null)
            _laptop.Remove(Mains);
        else
            _laptop.Put(Mains, mains);
        if (usb is not null)
            PutUsb(usb, "System");

        Assert.Equal((expected, doubtful), AutoMode.ReadSource(_laptop));
    }

    [Fact]
    public void IgnoresThePowerOfOtherDevices()
    {
        PutUsb("1", "Device");

        Assert.False(AutoMode.ReadSource(_laptop).OnMains);
    }

    [Fact]
    public void WaitsForALateBattery()
    {
        Plug(true);
        Expect(0, "auto", "on");
        _laptop.Put(Mains, "0");
        _whileWaiting = waited => _laptop.Put(Status, waited < TimeSpan.FromSeconds(8) ? "Charging" : "Discharging");

        Expect(0, "auto", "apply");

        Assert.Equal("low-power", Mode);
    }

    [Fact]
    public void LeavesTheCustomModeAlone()
    {
        _laptop.Put($"{FakeLaptop.Profile}/profile", "custom");
        Assert.Contains("\"custom\" and stays", Expect(0, "auto", "on"));
        Plug(true);
        Assert.Contains("\"custom\" and stays", Expect(0, "auto", "apply"));

        Assert.Empty(_laptop.Writes);
        // Leaving it by hand is a choice like any other.
        _laptop.Put($"{FakeLaptop.Profile}/profile", "balanced");
        Expect(0, "auto", "apply");
        Assert.Empty(_laptop.Writes);
    }

    [Fact]
    public void TriesAgainAfterAFailure()
    {
        Expect(0, "auto", "on");
        Plug(true);
        _laptop.Intercept = (_, _) => throw new IOException("Input/output error");
        Assert.Contains("Input/output error", Expect(1, "auto", "apply"));

        _laptop.Intercept = (_, _) => false;
        Expect(0, "auto", "apply");
        Assert.Equal("performance", Mode);
    }

    [Theory]
    [InlineData("[battery]\nmode=custom\n[mains]\nmode=performance", "cannot be set automatically")]
    [InlineData("[battery]\nmode=low-power\nppt_pl1_spl=40\n[mains]\nmode=performance", "unknown settings")]
    [InlineData("", "unknown settings")]
    public void RefusesSettingsThatItDoesNotKnow(string config, string reason)
    {
        Expect(0, "auto", "on");
        _laptop.Remove("run/blackbook");
        _laptop.Put($"{FakeLaptop.Profile}/profile", "balanced");
        _laptop.Put(AutoMode.ConfigFile, config);

        Assert.Contains(reason, Expect(1, "auto", "apply"));

        Assert.Equal("balanced", Mode);
        Assert.NotNull(AutoMode.Read(_laptop).Problem);
    }

    [Fact]
    public void AnUpdateRenewsTheFilesButNotTheChoiceOrTheMode()
    {
        Expect(0, "auto", "on", "mains=balanced");
        _laptop.Put($"{FakeLaptop.Profile}/profile", "performance");
        _laptop.Put(AutoMode.UnitFile, "old");
        _laptop.Remove(AutoMode.RuleFile);
        Assert.Contains("missing or changed", Expect(0, "auto"));

        Assert.Contains("stay on", Expect(0, "auto", "update"));

        Assert.Null(AutoMode.Read(_laptop).Problem);
        Assert.Equal(new AutoSettings("low-power", "balanced"), AutoMode.Read(_laptop).Settings);
        Assert.Equal("performance", Mode);
    }

    [Fact]
    public void NamesOtherPowerTools()
    {
        _laptop.Put("proc/812/comm", "tuned-ppd");

        Assert.Contains("TuneD is running", Expect(0, "auto"));
        Assert.Contains("TuneD is running", Expect(0, "auto", "on"));
        Assert.Contains("automatic modes are on too", Doctor.Read(_laptop, _ => true).Single(c => c.Name == "Other power tools").Advice);
    }

    [Theory]
    [InlineData(null, "auto", "on", "mains=balanced")]
    [InlineData(null, "auto", "off")]
    [InlineData("Only these", "auto", "apply")]
    [InlineData("Only these", "auto", "update")]
    [InlineData("Only these", "auto")]
    public void OnlyOnAndOffRunThroughPkexec(string? refusal, params string[] args)
    {
        if (refusal is null)
            Assert.Null(Elevation.Refusal(args, "1000"));
        else
            Assert.Contains(refusal, Elevation.Refusal(args, "1000"));
    }

    [Theory]
    [InlineData("auto", "maybe")]
    [InlineData("auto", "on", "low-power")]
    [InlineData("auto", "off", "now")]
    public void WrongUsage(params string[] args) => Expect(2, args);

    /// <summary>The charger is connected while "blackbook run" holds performance, which is also the mode for mains.</summary>
    [Theory]
    [InlineData(true, "performance")]
    [InlineData(false, "low-power")]
    public void RunKeepsTheModeOfANewPowerSource(bool plugged, string after)
    {
        Expect(0, "auto", "on");

        ModeRun.Hold("performance", _laptop, new StringWriter(), () =>
        {
            Plug(plugged);
            Expect(0, "auto", "apply");
        }, default);

        Assert.Equal(after, Mode);
    }

    [Fact]
    public void RunSaysWhyTheModeStays()
    {
        Expect(0, "auto", "on");
        var error = new StringWriter();

        Program.Run(["run", "--", "sh", "-c", $"echo mains > {_laptop.FullPath(AutoMode.SourceFile)}"], _laptop, new StringWriter(), error, modeRun: Demo.ModeRun(_laptop));

        Assert.Contains("stays performance, which is the automatic one", error.ToString());
        Assert.Equal("performance", Mode);
    }

    private string? Mode => _laptop.Read($"{FakeLaptop.Profile}/profile");

    private void Plug(bool connected)
    {
        _laptop.Put(Mains, connected ? "1" : "0");
        _laptop.Put(Status, connected ? "Charging" : "Discharging");
    }

    private void PutUsb(string online, string scope)
    {
        _laptop.Put($"{UsbC}/type", "USB");
        _laptop.Put($"{UsbC}/scope", scope);
        _laptop.Put($"{UsbC}/online", online);
    }

    private string[] Files() => new[] { AutoMode.ConfigFile, AutoMode.UnitFile, AutoMode.RuleFile, AutoMode.SourceFile }.Where(_laptop.Exists).ToArray();

    private string Expect(int exitCode, params string[] args)
    {
        _waited = TimeSpan.Zero;
        var output = new StringWriter();
        var auto = new AutoMode
        {
            IsRoot = _isRoot,
            ToolRefusal = () => _toolRefusal,
            Execute = command =>
            {
                _executed.Add(string.Join(' ', command));
                return _execute(command);
            },
            Wait = time =>
            {
                _waited += time;
                Assert.True(_waited < TimeSpan.FromMinutes(1), "Waits for ever.");
                _whileWaiting(_waited);
            }
        };
        var code = Program.Run(args, _laptop, output, output, autoMode: auto);
        Assert.True(code == exitCode, $"{code}: {output}");
        return output.ToString();
    }
}
