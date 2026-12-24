using System;
using System.IO;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

public class ChangeTests
{
    [Fact]
    public void SetsPowerModeOnTheGamezoneDevice()
    {
        using var laptop = FakeLaptop.Full("balanced");

        Assert.Equal(0, laptop.Run("mode", "performance").ExitCode);

        Assert.Equal("performance", laptop.Read($"{FakeLaptop.Profile}/profile"));
    }

    [Fact]
    public void RefusesModeThatIsNotOffered()
    {
        using var laptop = FakeLaptop.Full();

        var (exitCode, _, error) = laptop.Run("mode", "max-power");

        Assert.Equal(1, exitCode);
        Assert.Contains("low-power, balanced, performance, custom", error);
        Assert.Empty(laptop.Writes);
    }

    [Fact]
    public void FallsBackToTheSystemWideProfileWithoutCustom()
    {
        using var laptop = new FakeLaptop();
        laptop.Put("sys/firmware/acpi/platform_profile", "balanced");
        laptop.Put("sys/firmware/acpi/platform_profile_choices", "low-power balanced custom");

        Assert.Equal(1, laptop.Run("mode", "custom").ExitCode);
        Assert.Equal(0, laptop.Run("mode", "low-power").ExitCode);

        Assert.Equal(["platform_profile=low-power"], laptop.Writes);
    }

    [Fact]
    public void SetsLimits()
    {
        using var laptop = FakeLaptop.Full();

        Assert.Equal(0, laptop.Run("limits", "ppt_pl1_spl=80", "ppt_pl2_sppt=140").ExitCode);

        Assert.Equal(["ppt_pl1_spl=80", "ppt_pl2_sppt=140"], laptop.Writes);
    }

    [Theory]
    [InlineData("ppt_pl2_sppt=161", "outside the range")]
    [InlineData("ppt_pl2_sppt=49", "outside the range")]
    [InlineData("ppt_pl2_sppt=-60", "not a whole number")]
    [InlineData("ppt_pl2_sppt=", "not a whole number")]
    [InlineData("ppt_pl1_spl=90", "more than once")]
    [InlineData("ppt_pl9=60", "not offered")]
    public void OneBadLimitStopsAllWrites(string bad, string reason)
    {
        using var laptop = FakeLaptop.Full();

        var (exitCode, _, error) = laptop.Run("limits", "ppt_pl1_spl=80", bad);

        Assert.Equal(1, exitCode);
        Assert.Contains(reason, error);
        Assert.Empty(laptop.Writes);
    }

    [Fact]
    public void RefusesValueOffTheFirmwareStep()
    {
        using var laptop = FakeLaptop.Full();

        Assert.Contains("step", laptop.Run("limits", "ppt_pl1_spl=61").Error);
        Assert.Empty(laptop.Writes);
    }

    [Theory]
    [InlineData("min_value")]
    [InlineData("max_value")]
    [InlineData("scalar_increment")]
    public void RefusesWhenTheRangeIsUnknown(string missing)
    {
        using var laptop = FakeLaptop.Full();
        laptop.Remove($"{FakeLaptop.Attributes}/ppt_pl2_sppt/{missing}");

        var (exitCode, _, error) = laptop.Run("limits", "ppt_pl2_sppt=140");

        Assert.Equal(1, exitCode);
        Assert.Contains("does not report a usable range", error);
        Assert.Empty(laptop.Writes);
    }

    [Fact]
    public void RefusesDefaultOutsideTheRangeBecauseTheKernelDoes()
    {
        using var laptop = FakeLaptop.Full();
        laptop.PutLimit("ppt_pl3_fppt", current: 150, min: 100, max: 200, step: 1, defaultValue: 210);

        Assert.Equal(1, laptop.Run("limits", "ppt_pl3_fppt=210").ExitCode);
        Assert.Empty(laptop.Writes);
    }

    [Fact]
    public void RefusesLimitsOutsideTheCustomMode()
    {
        using var laptop = FakeLaptop.Full("balanced");

        var (exitCode, _, error) = laptop.Run("limits", "ppt_pl1_spl=80");

        Assert.Equal(1, exitCode);
        Assert.Contains("blackbook mode custom", error);
        Assert.Empty(laptop.Writes);
    }

    [Fact]
    public void RestoresAllLimitsWhenALaterWriteFails()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Intercept = (_, value) => value == "140" ? throw new IOException("Invalid argument") : false;

        var (exitCode, _, error) = laptop.Run("limits", "ppt_pl1_spl=80", "ppt_pl2_sppt=140");

        Assert.Equal(1, exitCode);
        Assert.Contains("Invalid argument. The previous values were restored.", error);
        Assert.Contains("ppt_pl1_spl=80", laptop.Writes);
        Assert.Equal("60", laptop.Limit("ppt_pl1_spl"));
        Assert.Equal("120", laptop.Limit("ppt_pl2_sppt"));
    }

    [Fact]
    public void RestoresWhenTheFirmwareIgnoresAWrite()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Intercept = (_, value) => value == "140";

        var (exitCode, _, error) = laptop.Run("limits", "ppt_pl1_spl=80", "ppt_pl2_sppt=140");

        Assert.Equal(1, exitCode);
        Assert.Contains("reads back as 120 instead of 140", error);
        Assert.Equal("60", laptop.Limit("ppt_pl1_spl"));
    }

    [Fact]
    public void RestoresWhenOneLimitChangesAnother()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Intercept = (_, value) =>
        {
            if (value == "140")
                laptop.Put($"{FakeLaptop.Attributes}/ppt_pl1_spl/current_value", "70");
            return false;
        };

        var (exitCode, _, error) = laptop.Run("limits", "ppt_pl1_spl=80", "ppt_pl2_sppt=140");

        Assert.Equal(1, exitCode);
        Assert.Contains("ppt_pl1_spl reads back as 70 instead of 80", error);
        Assert.Equal("60", laptop.Limit("ppt_pl1_spl"));
        Assert.Equal("120", laptop.Limit("ppt_pl2_sppt"));
    }

    [Fact]
    public void SaysWhenRestoringFailed()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Intercept = (_, value) => value is "140" or "60" ? throw new IOException("Input/output error") : false;

        var (exitCode, _, error) = laptop.Run("limits", "ppt_pl1_spl=80", "ppt_pl2_sppt=140");

        Assert.Equal(1, exitCode);
        Assert.Contains("COULD NOT RESTORE ppt_pl1_spl (was 60, now 80)", error);
    }

    [Theory]
    [InlineData("mode", "balanced")]
    [InlineData("limits", "ppt_pl1_spl=80")]
    [InlineData("conservation", "on")]
    [InlineData("charge-type", "Fast")]
    [InlineData("reset")]
    public void DryRunWritesNothing(params string[] args)
    {
        using var laptop = FakeLaptop.Full();

        var (exitCode, output, _) = laptop.Run([.. args, "--dry-run"]);

        Assert.Equal(0, exitCode);
        Assert.Contains("Would set", output);
        Assert.Empty(laptop.Writes);
    }

    [Fact]
    public void ConservationUsesChargeTypes()
    {
        using var laptop = FakeLaptop.Full();

        Assert.Equal(0, laptop.Run("conservation", "on").ExitCode);
        Assert.True(new Power(laptop).Conservation);
        Assert.Equal(0, laptop.Run("conservation", "off").ExitCode);

        Assert.Equal(["charge_types=Long_Life", "charge_types=Standard"], laptop.Writes);
    }

    [Fact]
    public void ConservationOffKeepsFastCharging()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Put($"{FakeLaptop.Battery}/charge_types", "[Fast] Standard Long_Life");

        Assert.Equal(0, laptop.Run("conservation", "off").ExitCode);

        Assert.Empty(laptop.Writes);
    }

    [Fact]
    public void ConservationFallsBackToTheOlderFile()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Remove($"{FakeLaptop.Battery}/charge_types");
        laptop.Put(FakeLaptop.ConservationMode, "0");

        Assert.Equal(0, laptop.Run("conservation", "on").ExitCode);

        Assert.Equal(["conservation_mode=1"], laptop.Writes);
        Assert.Contains("conservation on", laptop.Run("status").Output);
    }

    [Theory]
    [InlineData("mode", "balanced")]
    [InlineData("limits", "ppt_pl1_spl=80")]
    [InlineData("conservation", "on")]
    [InlineData("charge-type", "Fast")]
    [InlineData("reset")]
    public void SaysWhenTheKernelDoesNotExposeAControl(params string[] args)
    {
        using var laptop = new FakeLaptop();

        var (exitCode, _, error) = laptop.Run(args);

        Assert.Equal(1, exitCode);
        Assert.Contains("not exposed by this kernel", error);
    }

    [Fact]
    public void ResetWritesDefaultsInCustomModeThenBalanced()
    {
        using var laptop = FakeLaptop.Full("performance");

        Assert.Equal(0, laptop.Run("reset").ExitCode);

        Assert.Equal(["profile=custom", "ppt_pl1_spl=55", "ppt_pl2_sppt=110", "profile=balanced"], laptop.Writes);
    }

    [Fact]
    public void ResetStillEndsInBalancedWhenALimitFails()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Intercept = (_, value) => value == "110" ? throw new IOException("Input/output error") : false;

        var (exitCode, _, error) = laptop.Run("reset");

        Assert.Equal(1, exitCode);
        Assert.Contains("Input/output error", error);
        Assert.Equal("balanced", laptop.Read($"{FakeLaptop.Profile}/profile"));
    }

    [Fact]
    public void ResetReportsLimitsWithoutAUsableDefault()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Remove($"{FakeLaptop.Attributes}/ppt_pl2_sppt/default_value");

        var (exitCode, _, error) = laptop.Run("reset");

        Assert.Equal(1, exitCode);
        Assert.Contains("ppt_pl2_sppt: the firmware does not report a default", error);
        Assert.Equal(["ppt_pl1_spl=55", "profile=balanced"], laptop.Writes);
    }

    [Theory]
    [InlineData("limits")]
    [InlineData("limits", "ppt_pl1_spl")]
    [InlineData("conservation", "maybe")]
    [InlineData("mode")]
    [InlineData("status", "--jsn")]
    [InlineData("reset", "--dryrun")]
    public void WrongUsageExitsWith2(params string[] args)
    {
        using var laptop = FakeLaptop.Full();

        Assert.Equal(2, laptop.Run(args).ExitCode);
        Assert.Empty(laptop.Writes);
    }

    [Fact]
    public void AsksForRootBeforeTheFirstWrite()
    {
        if (Environment.IsPrivilegedProcess)
            return; // Root ignores file permissions.

        using var laptop = FakeLaptop.Full();
        laptop.MakeReadOnly($"{FakeLaptop.Attributes}/ppt_pl2_sppt/current_value");

        var (exitCode, _, error) = laptop.Run("limits", "ppt_pl1_spl=80", "ppt_pl2_sppt=140");

        Assert.Equal(1, exitCode);
        Assert.Contains("needs root", error);
        Assert.Empty(laptop.Writes);
    }

    // The rest of the suite writes to ordinary files; this checks the write path against the kernel itself.
    [Fact]
    public void KernelWriteErrorsSurface()
    {
        var kernel = new Sysfs();

        kernel.Write("proc/self/comm", "blackbook-test");
        Assert.Equal("blackbook-test", kernel.Read("proc/self/comm"));
        Assert.Throws<IOException>(() => kernel.Write("proc/self/oom_score_adj", "not a number"));
    }
}
