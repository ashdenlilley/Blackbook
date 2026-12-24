using System;
using System.IO;
using System.Linq;
using LenovoLegionToolkit.Tuning;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

/// <summary>The automatic modes of the background service, and that it does nothing without settings.</summary>
public sealed class ServiceTests : IDisposable
{
    private readonly ServiceRig _rig = new();

    private FakeLaptop Laptop => _rig.Laptop;

    public void Dispose() => _rig.Dispose();

    [Fact]
    public void ChangesNothingWithoutSettings()
    {
        _rig.Start();
        _rig.Plug(true);
        _rig.Sleep(forgets: false);
        _rig.Send(ServiceEvent.Settings | ServiceEvent.Mode | ServiceEvent.Driver | ServiceEvent.Gpu);
        _rig.Reboot(clean: false);

        Assert.Empty(Laptop.Writes);
        Assert.Empty(_rig.Cpu.Commands);
        Assert.Equal(0, Laptop.Gpu!.Opened);
        Assert.Equal("", _rig.Log);
        Assert.False(Laptop.Exists(SavedTuningGuard.Active));
    }

    [Fact]
    public void FollowsTheSettingsAtOnceAndThenTheCharger()
    {
        _rig.Start();
        _rig.Run("auto", "on");
        Assert.Equal("low-power", _rig.Mode);

        _rig.Plug(true);
        Assert.Contains("On mains: set power mode: low-power -> performance", _rig.Log);
        _rig.Plug(false);
        Assert.Equal("low-power", _rig.Mode);

        _rig.Run("auto", "off");
        _rig.Plug(true);
        Assert.Equal("low-power", _rig.Mode);
    }

    [Fact]
    public void WaitsUntilTheChargerStaysConnected()
    {
        _rig.Start();
        _rig.Run("auto", "on");
        for (var i = 0; i < 20; i++)
        {
            _rig.Plug(i % 2 == 0, tell: false);
            _rig.Handle(ServiceEvent.Power);
            _rig.Time.Advance(TimeSpan.FromSeconds(0.5));
        }

        Assert.Equal(["profile=low-power"], Laptop.Writes);

        _rig.Plug(true, tell: false);
        _rig.Handle(ServiceEvent.Power);
        Assert.Equal(AutoMode.Settled, _rig.Due);
        // A new battery percentage is no reason to wait longer.
        _rig.Time.Advance(TimeSpan.FromSeconds(1.5));
        _rig.Handle(ServiceEvent.Power);
        Assert.Equal(TimeSpan.FromSeconds(0.5), _rig.Due);
    }

    [Fact]
    public void WaitsForALateBattery()
    {
        _rig.Plug(true, tell: false);
        _rig.Start();
        _rig.Run("auto", "on");
        Laptop.Put("sys/class/power_supply/ADP0/online", "0");
        _rig.Handle(ServiceEvent.Power);
        Assert.Equal(AutoMode.SettledWhenDoubtful, _rig.Due);
        _rig.Time.Advance(TimeSpan.FromSeconds(8));

        // The battery notices without a message, just before the time is up.
        Laptop.Put($"{FakeLaptop.Battery}/status", "Discharging");
        _rig.Send(ServiceEvent.None);
        Assert.Equal("low-power", _rig.Mode);
    }

    [Fact]
    public void KeepsAModeChosenByHandUntilTheNextRealChange()
    {
        _rig.Start();
        _rig.Run("auto", "on");
        _rig.Choose("performance");

        _rig.Send(ServiceEvent.Power);
        _rig.Sleep(forgets: false);
        _rig.Stop();
        _rig.Start(); // An update of Blackbook.
        Assert.Equal("performance", _rig.Mode);

        _rig.Plug(true);
        _rig.Plug(false);
        Assert.Equal("low-power", _rig.Mode);
    }

    [Fact]
    public void SetsTheModeOnceAfterEachBoot()
    {
        _rig.Start();
        _rig.Run("auto", "on");
        _rig.Reboot(mode: "performance");

        Assert.Equal("low-power", _rig.Mode);
    }

    [Fact]
    public void WaitsForTheDriverAfterTheBoot()
    {
        _rig.Start();
        _rig.Run("auto", "on");
        _rig.Stop();
        Laptop.Remove("run/blackbook");
        Laptop.MoveBehindLink("sys/class/platform-profile");
        Laptop.Remove("sys/class/platform-profile");
        _ = _rig.Log;

        _rig.Start();
        Assert.Equal("", _rig.Log);
        Directory.CreateSymbolicLink(Laptop.FullPath("sys/class/platform-profile"), Laptop.FullPath("sys/devices/platform-profile"));
        Laptop.Put($"{FakeLaptop.Profile}/profile", "balanced");
        _rig.Send(ServiceEvent.Driver);

        Assert.Equal("low-power", _rig.Mode);
    }

    [Fact]
    public void LeavesTheModeAloneWhenThePowerSourceIsUnknown()
    {
        _rig.Start();
        _rig.Run("auto", "on");
        Laptop.Remove("sys/class/power_supply/ADP0/online");
        Laptop.Put($"{FakeLaptop.Battery}/status", "Unknown");
        _rig.Send(ServiceEvent.Power);
        _rig.Send(ServiceEvent.Power);

        Assert.Single(_rig.Log.Split('\n'), l => l.Contains("unknown"));
        Assert.Equal(["profile=low-power"], Laptop.Writes);
    }

    [Fact]
    public void LeavesACustomModeAloneThatWasChosenByHand()
    {
        _rig.Start();
        _rig.Run("auto", "on");
        _rig.Choose("custom");
        _rig.Plug(true);

        Assert.Equal("custom", _rig.Mode);
        Assert.Contains("\"custom\" and stays", _rig.Log);
        _rig.Choose("balanced");
        _rig.Send(ServiceEvent.Power);
        Assert.Equal("balanced", _rig.Mode);
    }

    [Fact]
    public void TriesAgainAfterAFailureButSaysItOnce()
    {
        _rig.Start();
        _rig.Run("auto", "on");
        Laptop.Intercept = (_, _) => throw new IOException("Input/output error");
        _rig.Plug(true);
        _rig.Send(ServiceEvent.Power);
        Assert.Single(_rig.Log.Split('\n'), l => l.Contains("Input/output error"));

        Laptop.Intercept = (_, _) => false;
        _rig.Send(ServiceEvent.Power);
        Assert.Equal("performance", _rig.Mode);
    }

    [Theory]
    [InlineData("[battery]\nmode=custom\n[mains]\nmode=performance", "no limits are saved")]
    [InlineData("[battery]\nmode=low-power\nppt_pl1_spl=40\n[mains]\nmode=performance", "unknown settings")]
    [InlineData("", "unknown settings")]
    public void RefusesSettingsThatItDoesNotKnow(string config, string reason)
    {
        Laptop.Put(AutoMode.ConfigFile, config);
        _rig.Start();

        Assert.Contains(reason, _rig.Log);
        Assert.Empty(Laptop.Writes);
        Assert.NotNull(AutoMode.Read(Laptop).Problem);
    }

    /// <summary>power-profiles-daemon sets its saved profile when it starts, which is after this service.</summary>
    [Fact]
    public void CorrectsAPowerToolThatStartsOnce()
    {
        _rig.Start();
        _rig.Run("auto", "on");
        PutTool(812, "power-profiles-", age: 3);
        _rig.Choose("performance");
        Assert.Contains("power-profiles-daemon set performance when it started", _rig.Log);
        Assert.Equal("low-power", _rig.Mode);

        // From now on it is the user, through the desktop.
        _rig.Choose("performance");
        Assert.Equal("performance", _rig.Mode);
        PutTool(900, "tuned", age: 60);
        _rig.Choose("balanced");
        Assert.Equal("balanced", _rig.Mode);
    }

    [Fact]
    public void LeavesPowerToolsAloneWithoutSettings()
    {
        _rig.Start();
        PutTool(812, "power-profiles-", age: 3);
        _rig.Choose("performance");

        Assert.Equal("performance", _rig.Mode);
    }

    /// <summary>The charger is connected while "blackbook run" holds performance, which is also the mode for mains.</summary>
    [Theory]
    [InlineData(true, "performance")]
    [InlineData(false, "low-power")]
    public void RunKeepsTheModeOfANewPowerSource(bool plugged, string after)
    {
        _rig.Start();
        _rig.Run("auto", "on");

        ModeRun.Hold("performance", Laptop, new StringWriter(), () =>
        {
            _rig.Send(ServiceEvent.Mode);
            _rig.Plug(plugged);
        }, default);

        Assert.Equal(after, _rig.Mode);
    }

    [Theory]
    [InlineData("add@/a\0ACTION=add\0SUBSYSTEM=power_supply\0SEQNUM=1\0", ServiceEvent.Power)]
    [InlineData("add@/a\0ACTION=add\0SUBSYSTEM=platform-profile\0", ServiceEvent.Driver)]
    [InlineData("add@/a\0ACTION=add\0SUBSYSTEM=firmware-attributes\0", ServiceEvent.Driver)]
    [InlineData("add@/a\0ACTION=add\0SUBSYSTEM=usb\0", ServiceEvent.None)]
    public void ReadsKernelMessages(string message, ServiceEvent expected) =>
        Assert.Equal(expected, ServiceEvents.Classify(message.Select(c => (byte)c).ToArray()));

    /// <summary>The real listener on real files. The kernel's own messages need a real system.</summary>
    [Fact]
    public void NoticesFiles()
    {
        Directory.CreateDirectory(Laptop.FullPath("etc/blackbook"));
        Directory.CreateDirectory(Laptop.FullPath("run/blackbook"));
        using var events = new ServiceEvents(Laptop);
        Laptop.Run("auto", "on");
        Assert.True(Wait().HasFlag(ServiceEvent.Settings));
        Laptop.Run("auto", "off");
        Assert.True(Wait().HasFlag(ServiceEvent.Settings));

        File.ReadAllText(Laptop.FullPath("dev/nvidia0"));
        Assert.False(Wait(0).HasFlag(ServiceEvent.Gpu));
        events.WatchGpu(true);
        File.ReadAllText(Laptop.FullPath("dev/nvidia0"));
        Assert.True(Wait().HasFlag(ServiceEvent.Gpu));
        File.ReadAllText(Laptop.FullPath("dev/nvidia0"));
        Laptop.Run("auto", "on");
        events.ForgetGpu();
        var found = Wait();
        Assert.True(found.HasFlag(ServiceEvent.Settings));
        Assert.False(found.HasFlag(ServiceEvent.Gpu));

        // The driver may come later.
        Laptop.Remove("dev/nvidia0");
        Laptop.Put("dev/nvidia0", "");
        Assert.True(Wait().HasFlag(ServiceEvent.Gpu));

        events.WakeUp();
        Assert.True(Wait().HasFlag(ServiceEvent.Wake));
        events.Stop();
        Assert.True(Wait(60).HasFlag(ServiceEvent.Stop));

        ServiceEvent Wait(int seconds = 5) => events.Wait(TimeSpan.FromSeconds(seconds));
    }

    [Theory]
    [InlineData(true, true, true, CheckState.Ok, "starts at each boot")]
    [InlineData(true, true, false, CheckState.Missing, "NOT running; run")]
    [InlineData(true, false, true, CheckState.Missing, "does NOT start at boot")]
    [InlineData(true, false, false, CheckState.Missing, "NOT running and does not start")]
    [InlineData(false, false, false, CheckState.Missing, "not installed")]
    public void SaysWhetherItRuns(bool installed, bool enabled, bool running, CheckState expected, string text)
    {
        if (!installed)
            Laptop.Remove(ServiceState.UnitFile);
        if (!enabled)
            Laptop.Remove(ServiceState.EnabledLink);
        if (!running)
            Laptop.Remove(ServiceState.Processes);

        var check = Doctor.Read(Laptop, _ => true).Single(c => c.Name == "Background service");

        Assert.Equal(expected, check.State);
        Assert.Contains(text, check.Advice);
        Assert.Equal(running, !_rig.Run("service").Contains("NOT running\n"));
    }

    [Fact]
    public void OnlySystemdRunsIt()
    {
        Assert.Contains("Only systemd", Laptop.Run("service", "run").Error);
        Assert.NotNull(Elevation.Refusal(["service", "run"], "1000"));
    }

    private void PutTool(int pid, string name, int age)
    {
        Laptop.Put($"proc/{pid}/comm", name);
        Laptop.Put($"proc/{pid}/stat", $"{pid} ({name}) S 1 {pid} {pid} 0 -1 4194304 1 2 3 4 5 6 7 8 20 0 1 0 {(5000 - age) * 100} 0 0");
    }
}
