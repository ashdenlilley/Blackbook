using System;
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
    private bool _isRoot = true;

    public AutoModeTests() => _laptop.PutService();

    public void Dispose() => _laptop.Dispose();

    [Fact]
    public void OnlyChangesTheSettings()
    {
        Assert.Contains("Automatic modes: off", Expect(0, "auto"));
        Assert.Contains("low-power on battery, performance on mains", Expect(0, "auto", "on"));
        Assert.Matches("(?s)on\nOn battery: +low-power\nOn mains: +performance\nPower source: +battery\n", Expect(0, "auto"));
        Assert.Null(AutoMode.Read(_laptop).Problem);

        Expect(0, "auto", "off");
        Assert.False(_laptop.Exists(AutoMode.ConfigFile));
        Assert.Contains("already off", Expect(0, "auto", "off"));
        Assert.Empty(_laptop.Writes);
    }

    [Fact]
    public void SaysWhenNothingFollowsTheSettings()
    {
        _laptop.Remove(ServiceState.Processes);

        Assert.Contains("NOT running", Expect(0, "auto", "on"));
        Assert.Contains("NOT running", Expect(0, "auto"));
    }

    [Theory]
    [InlineData("battery=custom", "needs saved limits")]
    [InlineData("mains=max-power", "not offered")]
    [InlineData("mains=", "not offered")]
    [InlineData("mains=balanced mains=performance", "more than once")]
    public void RefusesModes(string modes, string reason)
    {
        Assert.Contains(reason, Expect(1, ["auto", "on", .. modes.Split(' ')]));
        Assert.False(_laptop.Exists(AutoMode.ConfigFile));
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
    public void NeedsRootButNotForADryRun()
    {
        _isRoot = false;
        Assert.Contains("needs root", Expect(1, "auto", "on"));
        Assert.Contains("Would use low-power on battery", Expect(0, "auto", "on", "--dry-run"));
        Assert.Contains("already off", Expect(0, "auto", "off", "--dry-run"));
        Assert.False(_laptop.Exists(AutoMode.ConfigFile));

        _isRoot = true;
        Expect(0, "auto", "on");
        Assert.Contains("Would remove", Expect(0, "auto", "off", "--dry-run"));
        Assert.True(_laptop.Exists(AutoMode.ConfigFile));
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
    [InlineData("auto", "apply")]
    public void WrongUsage(params string[] args) => Expect(2, args);

    [Fact]
    public void RunSaysWhyTheModeStays()
    {
        Expect(0, "auto", "on");
        _laptop.Put(AutoMode.SourceFile, "battery");
        var error = new StringWriter();

        Program.Run(["run", "--", "sh", "-c", $"echo mains > {_laptop.FullPath(AutoMode.SourceFile)}"], _laptop, new StringWriter(), error, modeRun: Demo.ModeRun(_laptop));

        Assert.Contains("stays performance, which is the automatic one", error.ToString());
        Assert.Equal("performance", Mode);
    }

    private string? Mode => _laptop.Read($"{FakeLaptop.Profile}/profile");

    private void PutUsb(string online, string scope)
    {
        _laptop.Put($"{UsbC}/type", "USB");
        _laptop.Put($"{UsbC}/scope", scope);
        _laptop.Put($"{UsbC}/online", online);
    }

    private string Expect(int exitCode, params string[] args)
    {
        var output = new StringWriter();
        var code = Program.Run(args, _laptop, output, output, autoMode: new() { IsRoot = _isRoot });
        Assert.True(code == exitCode, $"{code}: {output}");
        return output.ToString();
    }
}
