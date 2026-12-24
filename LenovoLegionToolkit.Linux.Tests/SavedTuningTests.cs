using System;
using System.IO;
using System.Linq;
using LenovoLegionToolkit.Tuning;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

public sealed class SavedTuningTests : IDisposable
{
    private const string Text = "# Written by \"blackbook tuning save\". Do not edit: a changed file is not loaded.\n[limits]\nppt_pl1_spl=80\nppt_pl2_sppt=140\n[cpu-voltage]\noffset=-60\n[gpu]\ncore=150\nmemory=0\nmax-clock=1695\n";

    private readonly ServiceRig _rig = new();

    private FakeLaptop Laptop => _rig.Laptop;
    private FakeGpu Gpu => Laptop.Gpu!;
    private (string?, string?) Limits => (Laptop.Limit("ppt_pl1_spl"), Laptop.Limit("ppt_pl2_sppt"));
    private int Core => Gpu.Offsets[GpuClock.Core].Current;

    public void Dispose() => _rig.Dispose();

    // --- The file and the commands ---

    [Fact]
    public void SavesWhatIsActiveAndNothingElse()
    {
        SaveAll();

        Assert.Equal(Text, File.ReadAllText(Laptop.FullPath(SavedTuning.File)));
        Assert.Contains("\nmsr\n", File.ReadAllText(Laptop.FullPath(SavedTuning.ModuleFile)));
        var shown = _rig.Run("tuning");
        Assert.Contains("ppt_pl1_spl=80 ppt_pl2_sppt=140", shown);
        Assert.Contains("-60 mV", shown);

        Assert.Contains("core=150 memory=0 max-clock=1695", shown);
        Assert.Contains("Forgot gpu", _rig.Run("tuning", "off", "gpu"));
        Assert.Null(SavedTuning.Read(Laptop)!.Gpu);
        Assert.Equal(-60, SavedTuning.Read(Laptop)!.CpuVoltage);
        _rig.Run("tuning", "off");
        Assert.False(Laptop.Exists(SavedTuning.File));
        Assert.False(Laptop.Exists(SavedTuning.ModuleFile));
        Assert.Contains("Nothing is saved", _rig.Run("tuning", "off"));
    }

    [Theory]
    [InlineData("offset=-60", "offset=-061")]
    [InlineData("offset=-60", "offset=-60 ")]
    [InlineData("offset=-60\n", "offset=-60\nextra=1\n")]
    [InlineData("offset=-60\n", "offset=-60\noffset=-60\n")]
    [InlineData("[cpu-voltage]\noffset=-60\n", "[cpu-voltage]\n")]
    [InlineData("core=150\n", "")]
    [InlineData("ppt_pl2_sppt=140", "ppt_pl2_sppt=1e2")]
    [InlineData("[limits]", "[limit]")]
    [InlineData("max-clock=1695\n", "max-clock=1695")]
    [InlineData("# Written", "# written")]
    public void RejectsAChangedFileAsAWhole(string from, string to)
    {
        Assert.Contains(from, Text);
        Assert.NotNull(SavedTuning.Parse(Text));
        Directory.CreateDirectory(Laptop.FullPath("etc/blackbook"));
        File.WriteAllText(Laptop.FullPath(SavedTuning.File), Text.Replace(from, to));

        _rig.Start();

        Assert.Empty(Laptop.Writes);
        Assert.Empty(_rig.Cpu.Commands);
        Assert.Empty(Gpu.Writes);
        Assert.Contains("not what Blackbook wrote", _rig.Log);
        Assert.Contains("not what Blackbook wrote", _rig.Run("service"));
        _rig.Run("tuning", "off");
        Assert.DoesNotContain("not what", _rig.Run("service"));
    }

    [Fact]
    public void RefusesToSaveWhatCouldNotBeLoaded()
    {
        Assert.Contains("only work in the \"custom\"", _rig.Answer("", 1, "tuning", "save", "limits"));
        Assert.Contains("0 mV", _rig.Answer("", 1, "tuning", "save", "cpu-voltage"));
        Assert.Contains("no tuning", _rig.Answer("", 1, "tuning", "save", "gpu"));
        Assert.Contains("Nothing was saved", _rig.Answer("", 1, "tuning", "save"));
        _rig.Cpu.Put(0, -31);
        Assert.Contains("different offsets", _rig.Answer("", 1, "tuning", "save", "cpu-voltage"));

        // One that was named and refused stops the other too.
        Gpu.SetOffset(GpuClock.Core, 100);
        Assert.Contains("Nothing was saved", _rig.Answer("", 1, "tuning", "save", "gpu", "limits"));
        Assert.False(Laptop.Exists(SavedTuning.File));
        Assert.Contains("Not saved: limits", _rig.Run("tuning", "save"));
    }

    [Fact]
    public void DoesNotSaveATrial()
    {
        Laptop.Put($"{FakeLaptop.Profile}/profile", "custom");
        Laptop.Put(TuningState.ByHandFile(TuningKind.CustomMode), "trying 4711");
        Laptop.Put("proc/4711/comm", "blackbook");
        Assert.Contains("on trial", _rig.Answer("", 1, "tuning", "save", "limits"));

        // It was killed, so nobody undoes it any more.
        Laptop.Remove("proc/4711");
        _rig.Run("tuning", "save", "limits");
    }

    [Theory]
    [InlineData(true, "tuning", "save")]
    [InlineData(true, "tuning", "save", "gpu", "limits")]
    [InlineData(true, "tuning", "off", "cpu-voltage")]
    [InlineData(true, "tuning", "load")]
    [InlineData(false, "tuning")]
    [InlineData(false, "tuning", "save", "fans")]
    [InlineData(false, "tuning", "save", "gpu", "gpu")]
    [InlineData(false, "tuning", "load", "gpu")]
    [InlineData(false, "tuning", "off", "--dry-run")]
    public void OnlyExactCommandsRunThroughPkexec(bool allowed, params string[] args) =>
        Assert.Equal(allowed, Elevation.Refusal(args, "1000") is null);

    [Fact]
    public void NeedsRootAndTheService()
    {
        var output = new StringWriter();
        Assert.Equal(1, Program.Run(["tuning", "save"], Laptop, output, output, autoMode: new() { IsRoot = false }));
        Assert.Contains("needs root", output.ToString());

        SaveAll();
        Laptop.Remove(ServiceState.Processes);
        Assert.Contains("not running", _rig.Answer("", 1, "tuning", "load"));
        Assert.False(Laptop.Exists(TuningState.LoadRequest));
    }

    // --- Loading ---

    [Fact]
    public void LoadsEverythingAfterABoot()
    {
        SaveAll();
        _rig.Reboot();

        AssertAllActive();
        // -60 mV in two steps, because each may only go 30 mV lower.
        Assert.Equal(["0=-31", "2=-31", "0=-61", "2=-61"], _rig.Cpu.Writes);
        Assert.Equal(["cap=210-1695", "Core=150"], Gpu.Writes);
        Assert.Equal(["profile=custom", "ppt_pl1_spl=80", "ppt_pl2_sppt=140"], Laptop.Writes);
        Assert.True(Laptop.Exists(SavedTuningGuard.Marker));
        Assert.Equal(3, ServiceState.Read(Laptop).Saved.Count(s => s.State == "loaded"));
    }

    [Fact]
    public void WritesTheMarkersBeforeTheHardware()
    {
        SaveAll();
        var missed = 0;
        Laptop.Intercept = (_, _) => Check();
        _rig.Cpu.Intercept = (_, _) => Check();
        _rig.Reboot();
        Assert.Equal(0, missed);

        bool Check()
        {
            if (Laptop.Read(SavedTuningGuard.Active) != Laptop.Read(ServiceRig.Boot) || !Laptop.Exists(SavedTuningGuard.Marker))
                missed++;
            return false;
        }
    }

    [Fact]
    public void LoadsNothingWithoutCrashProtection()
    {
        SaveAll();
        _rig.Stop();
        Laptop.Remove("var/lib/blackbook");
        Laptop.Put("var/lib/blackbook", "a file, so that no file can be written below it");

        _rig.Reboot(clean: false);

        Assert.Contains("crash protection does not work", _rig.Log);
        Assert.Empty(_rig.Cpu.Writes);
        Assert.Empty(Gpu.Writes);
        Assert.Empty(Laptop.Writes);
    }

    [Fact]
    public void SkipsARefusedLimitAndLoadsTheOthers()
    {
        SaveAll();
        _rig.Stop();
        Laptop.PutLimit("ppt_pl2_sppt", current: 120, min: 50, max: 130, step: 1, defaultValue: 110);
        _rig.Reboot();

        Assert.Equal(("80", "120"), Limits);
        Assert.Equal("custom", _rig.Mode);
        Assert.Contains("Saved limit skipped: ppt_pl2_sppt: 140 is outside the range", _rig.Log);
        Assert.Contains("without ppt_pl2_sppt", _rig.Run("service"));
    }

    [Fact]
    public void StaysOutOfCustomWhenNoLimitCanBeUsed()
    {
        SaveAll();
        _rig.Stop();
        Laptop.PutLimit("ppt_pl1_spl", current: 60, min: 40, max: 70, step: 5, defaultValue: 55);
        Laptop.PutLimit("ppt_pl2_sppt", current: 120, min: 50, max: 130, step: 1, defaultValue: 110);
        _rig.Reboot();

        Assert.Empty(Laptop.Writes);
        Assert.Contains("the power mode stays balanced", _rig.Log);
    }

    [Fact]
    public void LeavesCustomAgainWhenALimitDoesNotReadBack()
    {
        SaveAll();
        _rig.Stop();
        Laptop.Intercept = (_, value) => value == "140";
        _rig.Reboot();

        Assert.Equal("balanced", _rig.Mode);
        Assert.Contains("reads back as 120 instead of 140", _rig.Log);
        Assert.Contains("The power mode is balanced again", _rig.Run("service"));
    }

    [Fact]
    public void RestoresTheVoltageWhenAStepFails()
    {
        SaveAll();
        _rig.Cpu.Intercept = (plane, offset) => plane == 2 && offset == -61;
        _rig.Reboot();

        Assert.Equal((0, 0), (_rig.Cpu.Offset(0), _rig.Cpu.Offset(2)));
        Assert.Contains("The offsets from before are active", _rig.Log);
    }

    [Fact]
    public void DoesNotLoadALockedVoltage()
    {
        SaveAll();
        _rig.Cpu.Registers[0x195] = 1 << 1;
        _rig.Reboot();

        Assert.Empty(_rig.Cpu.Writes);
        Assert.Contains("Undervolt protection is on", _rig.Log);
        Assert.Equal(150, Core);
    }

    [Fact]
    public void LoadsNoCoreOffsetWithoutItsCap()
    {
        SaveAll();
        Gpu.Clocks = [210, 3105];
        _rig.Reboot();

        Assert.Empty(Gpu.Writes);
        Assert.Contains("not loaded", _rig.Run("service"));
    }

    // --- Limits and modes ---

    [Fact]
    public void LimitsNeedToBeSavedForAnAutomaticCustomMode()
    {
        _rig.Start();
        Assert.Contains("needs saved limits", _rig.Answer("", 1, "auto", "on", "mains=custom"));
        SaveAll();
        _rig.Run("mode", "balanced");
        _rig.Run("auto", "on", "mains=custom");
        Assert.Equal("low-power", _rig.Mode);

        _rig.PutLimits(60, 120);
        _rig.Plug(true);
        Assert.Equal("custom", _rig.Mode);
        Assert.Equal(("80", "140"), Limits);

        // The service chose it, so it may leave it too.
        _rig.Plug(false);
        Assert.Equal("low-power", _rig.Mode);
        Assert.Contains("not active", _rig.Run("service"));
    }

    [Fact]
    public void ACustomModeByHandStaysAlsoWhenLimitsAreSaved()
    {
        SaveAll();
        _rig.Run("auto", "on", "mains=custom");
        _rig.Choose("custom");
        _rig.Plug(true); // Asks for custom, so the saved limits replace those by hand.
        _rig.Plug(false);
        Assert.Equal("low-power", _rig.Mode);

        _rig.Run("auto", "on");
        _rig.Choose("custom");
        _rig.Plug(true);
        Assert.Equal("custom", _rig.Mode);
    }

    [Fact]
    public void LeavesTheCustomModeThatTheFirmwareKeptOverTheBoot()
    {
        SaveAll();
        _rig.Plug(true);
        _rig.Run("auto", "on", "mains=custom");
        _rig.Stop();
        _rig.Plug(false, tell: false);
        _rig.Reboot(mode: "custom");

        Assert.Equal("low-power", _rig.Mode);
    }

    [Fact]
    public void SavedLimitsAreNotUsedWhenTheAutomaticModesDoNotIncludeCustom()
    {
        _rig.Start();
        _rig.Run("auto", "on");
        _rig.Choose("custom");
        Assert.Contains("do not include custom", _rig.Run("tuning", "save", "limits"));
        _rig.Reboot();
        Assert.Equal("low-power", _rig.Mode);

        // Without them they are, but only at the next boot and not at an update.
        _rig.Run("auto", "off");
        _rig.Stop();
        _rig.Start();
        Assert.Equal("low-power", _rig.Mode);
        _rig.Reboot();
        Assert.Equal("custom", _rig.Mode);
    }

    [Fact]
    public void GoesBackToCustomAfterPowerProfilesDaemonStarted()
    {
        SaveAll();
        _rig.Reboot();
        Laptop.Put("proc/812/comm", "power-profiles-");
        Laptop.Put("proc/812/stat", "812 (power-profiles-) S 1 812 812 0 -1 0 1 2 3 4 5 6 7 8 20 0 1 0 499800 0 0");
        _rig.PutLimits(60, 120);
        _rig.Choose("balanced");

        Assert.Equal("custom", _rig.Mode);
        Assert.Equal(("80", "140"), Limits);
        _rig.Choose("balanced");
        Assert.Equal("balanced", _rig.Mode);
    }

    // --- Sleep and the GPU ---

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestoresEverythingAfterSleep(bool forgets)
    {
        SaveAll();
        _rig.Reboot();
        _rig.Sleep(forgets);

        AssertAllActive();
        // Sleep removed it; tuning is active again, whoever kept it.
        Assert.True(Laptop.Exists(SavedTuningGuard.Active));
    }

    [Fact]
    public void RestoresACustomModeThatSleepEnded()
    {
        SaveAll();
        _rig.Reboot();
        Laptop.Put($"{FakeLaptop.Profile}/profile", "balanced");
        _rig.PutLimits(60, 120);
        _rig.Send(ServiceEvent.Mode | ServiceEvent.Wake);

        Assert.Equal("custom", _rig.Mode);
        Assert.Equal(("80", "140"), Limits);
    }

    [Fact]
    public void ANewPowerSourceDuringSleepWins()
    {
        SaveAll();
        _rig.Plug(true);
        _rig.Run("auto", "on", "mains=custom");
        Assert.Equal("custom", _rig.Mode);
        _rig.Plug(false, tell: false);
        _rig.Sleep();

        Assert.Equal("low-power", _rig.Mode);
    }

    [Fact]
    public void ValuesByHandAreLeftAloneUntilTheNextBoot()
    {
        SaveAll();
        _rig.Reboot();
        _rig.Run("limits", "ppt_pl1_spl=70");
        _rig.Run("cpu-voltage", "-30");
        Assert.Contains("comes back at the next start", _rig.Run("gpu", "reset"));
        _rig.Sleep();
        _rig.Send(ServiceEvent.Gpu);

        Assert.Equal(("60", "120"), Limits);
        Assert.Equal(0, _rig.Cpu.Offset(0));
        Assert.Equal(0, Core);
        Assert.Contains("changed by hand", _rig.Run("tuning"));
        _rig.Reboot();
        AssertAllActive();
    }

    [Fact]
    public void AnUndoneTrialIsNoChangeByHand()
    {
        SaveAll();
        _rig.Reboot();
        _rig.Answer("", 1, "cpu-voltage", "-90");
        _rig.Answer("", 1, "gpu", "core=100");
        _rig.Sleep();

        AssertAllActive();
    }

    [Fact]
    public void ResetSaysThatSavedTuningComesBack()
    {
        Assert.DoesNotContain("comes back", _rig.Run("reset"));
        SaveAll();
        _rig.Reboot();
        Assert.Contains("(limits, gpu) comes back at the next start. To forget it: sudo blackbook tuning off", _rig.Run("reset"));
        Assert.Equal("balanced", _rig.Mode);
        _rig.Sleep();
        Assert.Equal("balanced", _rig.Mode);
        Assert.Equal(0, Core);
    }

    [Fact]
    public void DoesNotWakeTheGpu()
    {
        SaveAll();
        _rig.Stop();
        Laptop.Put($"{FakeGpu.Device}/power/runtime_status", "suspended");
        var opened = Gpu.Opened;
        _rig.Reboot();
        _rig.Sleep();
        _rig.Send(ServiceEvent.Gpu); // It fell asleep again before the check.

        Assert.Equal(opened, Gpu.Opened);
        Assert.Contains("waiting: until a program uses the GPU", _rig.Run("tuning"));

        Laptop.Put($"{FakeGpu.Device}/power/runtime_status", "active");
        _rig.Send(ServiceEvent.Gpu);
        Assert.Equal(150, Core);
        Assert.Equal(1695, Gpu.Cap);
    }

    [Fact]
    public void LoadsTheGpuAgainWhenTheDriverForgotIt()
    {
        SaveAll();
        _rig.Reboot();
        Gpu.Writes.Clear();
        _rig.Send(ServiceEvent.Gpu);
        Assert.Empty(Gpu.Writes); // Nothing is written while the values are active.

        Gpu.SetOffset(GpuClock.Core, 0);
        _rig.Send(ServiceEvent.Gpu);
        Assert.Equal(150, Core);

        // A program that asks every second is not answered every second.
        _rig.Handle(ServiceEvent.Gpu);
        Assert.Equal(Service.GpuPause, _rig.Due);
    }

    [Fact]
    public void WaitsForTheGpuDriver()
    {
        SaveAll();
        _rig.Stop();
        Laptop.Remove("dev/nvidia0");
        var opened = Gpu.Opened;
        _rig.Reboot();
        Assert.Equal(opened, Gpu.Opened);

        Laptop.Put("dev/nvidia0", "");
        _rig.Send(ServiceEvent.Gpu);
        Assert.Equal(150, Core);
    }

    // --- Crash protection ---

    [Fact]
    public void SkipsOnceAfterAFreezeAndLoadsAtTheNextBoot()
    {
        SaveAll();
        _rig.Reboot();
        _rig.Reboot(clean: false);

        AssertNothingActive();
        Assert.Contains("froze or lost its power", _rig.Log);
        var shown = _rig.Run("service");
        Assert.Contains("Saved tuning was skipped at this start", shown);
        Assert.Contains("tuning load", shown);
        Assert.Contains("skipped", Doctor.Read(Laptop, _ => true).Single(c => c.Name == "Background service").Advice);

        // Also after an update, sleep and new programs on the GPU.
        _rig.Stop();
        _rig.Start();
        _rig.Sleep();
        _rig.Send(ServiceEvent.Gpu);
        AssertNothingActive();

        _rig.Reboot();
        AssertAllActive();
        Assert.DoesNotContain("skipped", _rig.Run("service"));
    }

    [Fact]
    public void NoticesAFreezeHoursLater()
    {
        SaveAll();
        _rig.Reboot();
        _rig.Time.Advance(TimeSpan.FromHours(5));
        Assert.False(Laptop.Exists(SavedTuningGuard.Marker));

        _rig.Reboot(clean: false);

        AssertNothingActive();
    }

    [Fact]
    public void SkipsAgainWhenTheSkippedStartFreezesEarlyToo()
    {
        SaveAll();
        _rig.Reboot();
        _rig.Time.Advance(TimeSpan.FromHours(5));
        _rig.Reboot(clean: false);
        _rig.Reboot(clean: false);
        AssertNothingActive();

        _rig.Time.Advance(SavedTuningGuard.HealthyPeriod);
        _rig.Reboot(clean: false); // This one was healthy and had no tuning, so it says nothing about the tuning.
        AssertAllActive();
    }

    [Fact]
    public void AnEmptyBatteryDuringSleepIsNoFreeze()
    {
        SaveAll();
        _rig.Reboot();
        Laptop.Remove(SavedTuningGuard.Active);
        Laptop.Remove(SavedTuningGuard.Marker);

        _rig.Reboot(clean: false);

        AssertAllActive();
    }

    [Fact]
    public void AKilledServiceIsNoFreezeUntilItKeepsHappening()
    {
        SaveAll();
        _rig.Reboot();
        _rig.Time.Advance(SavedTuningGuard.HealthyPeriod);
        for (var i = 0; i < 10; i++)
            _rig.Start();
        Assert.Null(ServiceState.Read(Laptop).Skipped);

        // Now it dies each time shortly after it began to load.
        _rig.Reboot();
        _rig.Cpu.Writes.Clear();
        for (var i = 1; i <= SavedTuningGuard.MaxCrashes; i++)
        {
            Assert.Null(ServiceState.Read(Laptop).Skipped);
            Laptop.Remove(TuningState.StateFile(TuningKind.CpuVoltage));
            _rig.Cpu.Put(0, 0);
            _rig.Cpu.Put(2, 0);
            _rig.Start();
        }

        Assert.Contains("the service stopped 3 times", ServiceState.Read(Laptop).Skipped);
        Assert.Equal(0, _rig.Cpu.Offset(0));
    }

    [Fact]
    public void AutomaticModesWorkWhileTuningIsSkipped()
    {
        SaveAll();
        _rig.Run("auto", "on", "mains=custom", "battery=low-power");
        _rig.Reboot();
        _rig.Reboot(clean: false);
        Assert.Equal("low-power", _rig.Mode);
        _rig.Plug(true);

        Assert.Equal("balanced", _rig.Mode);
        Assert.Contains("the saved limits are skipped", _rig.Log);
        _rig.Plug(false);
        Assert.Equal("low-power", _rig.Mode);
    }

    [Fact]
    public void LeavesACustomModeThatTheFirmwareKeptWhenSkipping()
    {
        SaveAll();
        _rig.Reboot();
        _rig.Reboot(clean: false, mode: "custom");

        Assert.Equal("balanced", _rig.Mode);
    }

    [Theory]
    [InlineData("quiet blackbook.safe=1", false)]
    [InlineData("quiet blackbook.safe=10", true)]
    [InlineData("blackbook.safe=0", true)]
    public void AKernelOptionSkipsTuning(string options, bool loads)
    {
        SaveAll();
        _rig.Stop();
        Laptop.Put("proc/cmdline", options);
        _rig.Reboot();

        if (loads)
            AssertAllActive();
        else
            AssertNothingActive();
    }

    [Fact]
    public void LoadsSkippedTuningWhenAsked()
    {
        SaveAll();
        _rig.Reboot();
        _rig.Reboot(clean: false);
        Laptop.Put(TuningState.LoadRequest, "");
        _rig.Send(ServiceEvent.Load);

        AssertAllActive();
        Assert.False(Laptop.Exists(TuningState.LoadRequest));
        Assert.Null(ServiceState.Read(Laptop).Skipped);
        // It counts as tuning again.
        _rig.Reboot(clean: false);
        AssertNothingActive();
    }

    [Fact]
    public void AnUpdateChangesNothing()
    {
        SaveAll();
        _rig.Reboot();
        Clear();
        _rig.Stop();
        Assert.False(Laptop.Exists(SavedTuningGuard.Active));
        _rig.Start();

        Assert.Empty(Laptop.Writes);
        Assert.Empty(_rig.Cpu.Writes);
        Assert.Empty(Gpu.Writes);
        Assert.True(Laptop.Exists(SavedTuningGuard.Active));
    }

    private void SaveAll()
    {
        _rig.Start();
        _rig.Run("mode", "custom");
        _rig.Run("limits", "ppt_pl1_spl=80", "ppt_pl2_sppt=140");
        _rig.Run("cpu-voltage", "-30");
        _rig.Run("cpu-voltage", "-60");
        _rig.Run("gpu", "core=150", "max-clock=1695");
        Clear();
        _rig.Run("tuning", "save");
        Assert.Empty(Laptop.Writes); // Saving changes nothing in the hardware.
        Assert.Empty(_rig.Cpu.Writes);
    }

    private void Clear()
    {
        Laptop.Writes.Clear();
        _rig.Cpu.Writes.Clear();
        Gpu.Writes.Clear();
    }

    private void AssertAllActive()
    {
        Assert.Equal("custom", _rig.Mode);
        Assert.Equal(("80", "140"), Limits);
        Assert.Equal((-61, -61), (_rig.Cpu.Offset(0), _rig.Cpu.Offset(2)));
        Assert.Equal((150, 1695), (Core, Gpu.Cap));
    }

    private void AssertNothingActive()
    {
        Assert.NotEqual("custom", _rig.Mode);
        Assert.Equal((0, 0), (_rig.Cpu.Offset(0), _rig.Cpu.Offset(2)));
        Assert.Equal((0, null), (Core, Gpu.Cap));
    }
}
