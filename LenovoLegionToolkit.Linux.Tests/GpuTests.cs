using System;
using System.IO;
using System.Text.Json;
using LenovoLegionToolkit.Tuning.Tests;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

public sealed class GpuTests : IDisposable
{
    private static readonly GpuException Unsupported = new("Not Supported", unsupported: true);

    private readonly FakeLaptop _laptop = FakeLaptop.Full();
    private readonly FakeGpu _gpu;

    public GpuTests() => _gpu = _laptop.Gpu!;

    public void Dispose() => _laptop.Dispose();

    private int Core => _gpu.Offsets[GpuClock.Core].Current;
    private int Memory => _gpu.Offsets[GpuClock.Memory].Current;

    [Fact]
    public void KeepsWhatTheUserKeeps()
    {
        var (exitCode, output, _) = _laptop.Answer("keep\n", "gpu", "core=150", "memory=1000", "max-clock=1695");

        Assert.Equal(0, exitCode);
        Assert.Equal((150, 1000, 1695), (Core, Memory, _gpu.Cap));
        Assert.Contains("core offset: 0 MHz -> 150 MHz", output);
        Assert.Contains("max clock: not known -> 1695 MHz", output);
        Assert.Contains("including one that another tool may have set", output);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no\n")]
    public void UndoesOtherwise(string answer)
    {
        var (exitCode, output, _) = _laptop.Answer(answer, "gpu", "core=150", "memory=1000", "max-clock=1695");

        Assert.Equal(1, exitCode);
        Assert.Contains("Undone", output);
        Assert.Equal((0, 200, null), (Core, Memory, _gpu.Cap));
        Assert.False(_laptop.Exists(FakeGpu.RememberedCap));
    }

    [Fact]
    public void UndoesWhenNobodyAnswersInTime()
    {
        var input = new BlockingReader();

        Assert.Equal(1, Program.Run(["gpu", "core=150"], _laptop, TextWriter.Null, TextWriter.Null, input, new InstantTime(), openGpu: _gpu.Open));

        Assert.Equal(["Core=150", "Core=0"], _gpu.Writes);
    }

    [Fact]
    public void UndoGoesBackToTheRememberedCap()
    {
        _laptop.Answer("keep\n", "gpu", "max-clock=1680");

        var output = _laptop.Answer("", "gpu", "max-clock=1710").Output;

        Assert.Contains("Undo sets it back to 1680 MHz", output);
        Assert.Equal(1680, _gpu.Cap);
        Assert.Equal("1680", _laptop.Read(FakeGpu.RememberedCap));
    }

    [Fact]
    public void AHighOffsetNeverMeetsHighClocks()
    {
        _laptop.Answer("", "gpu", "core=150", "max-clock=1695");
        Assert.Equal(["cap=210-1695", "Core=150", "Core=0", "cap=off"], _gpu.Writes);

        _laptop.Answer("keep\n", "gpu", "core=150", "max-clock=1695");
        _gpu.Writes.Clear();
        _laptop.Answer("", "gpu", "core=0", "max-clock=off");
        Assert.Equal(["Core=0", "cap=off", "cap=210-1695", "Core=150"], _gpu.Writes);
    }

    [Theory]
    [InlineData("core=1001", "outside the range the driver reports (-1000..1000 MHz)")]
    [InlineData("core=-1001", "outside the range")]
    [InlineData("core=1.5", "not a whole number")]
    [InlineData("core=", "not a whole number")]
    [InlineData("core=off", "not a whole number")]
    [InlineData("memory=5", "more than once")]
    [InlineData("max-clock=0", "outside the clocks the driver supports (210..3105 MHz)")]
    [InlineData("max-clock=3106", "outside the clocks")]
    [InlineData("max-clock=1700", "the nearest are 1695 and 1710 MHz")]
    [InlineData("voltage=5", "not offered")]
    public void OneBadValueStopsAllWrites(string bad, string reason)
    {
        var (exitCode, _, error) = _laptop.Answer("keep\n", "gpu", "memory=1000", bad);

        Assert.Equal(1, exitCode);
        Assert.Contains(reason, error);
        Assert.Contains("Nothing was changed.", error);
        Assert.Empty(_gpu.Writes);
    }

    [Fact]
    public void RefusesUnknownRanges()
    {
        _gpu.Offsets[GpuClock.Core] = new(0, 0, 0);
        _gpu.Clocks = [];

        var error = _laptop.Answer("keep\n", "gpu", "core=0", "max-clock=1695").Error;

        Assert.Contains("core: the driver does not report a usable range", error);
        Assert.Contains("max-clock: the driver does not report the supported clocks", error);
        Assert.Empty(_gpu.Writes);
    }

    [Fact]
    public void RefusesWhenTheCurrentOffsetIsUnreadable()
    {
        _gpu.OffsetError = Unsupported;

        Assert.Contains("core: Not Supported", _laptop.Answer("keep\n", "gpu", "core=150").Error);
        Assert.Empty(_gpu.Writes);
    }

    [Fact]
    public void RestoresWhenALaterWriteFails()
    {
        _gpu.Intercept = write => write == "Memory=1000" ? throw new GpuException("Unknown Error") : false;

        var (exitCode, output, error) = _laptop.Answer("keep\n", "gpu", "core=150", "memory=1000", "max-clock=1695");

        Assert.Equal(1, exitCode);
        Assert.Contains("Setting the memory offset to 1000 MHz failed: Unknown Error. The previous values were restored.", error);
        Assert.DoesNotContain("Applied", output);
        Assert.Contains("Core=150", _gpu.Writes);
        Assert.Equal((0, 200, null), (Core, Memory, _gpu.Cap));
    }

    [Fact]
    public void RestoresWhenTheDriverIgnoresAWrite()
    {
        _gpu.Intercept = write => write == "Memory=1000";

        var error = _laptop.Answer("keep\n", "gpu", "core=150", "memory=1000").Error;

        Assert.Contains("the memory offset reads back as 200 MHz instead of 1000 MHz", error);
        Assert.Equal(0, Core);
    }

    [Fact]
    public void RestoresWhenOneOffsetChangesTheOther()
    {
        _gpu.Intercept = write =>
        {
            if (write == "Memory=1000")
                _gpu.Offsets[GpuClock.Core] = new(5, -1000, 1000);
            return false;
        };

        Assert.Contains("the core offset reads back as 5 MHz instead of 150 MHz", _laptop.Answer("keep\n", "gpu", "core=150", "memory=1000").Error);
        Assert.Equal((0, 200), (Core, Memory));
    }

    [Fact]
    public void AFailedUndoIsReportedAndLeavesTheCap()
    {
        _gpu.Intercept = write => write == "Core=0" ? throw new GpuException("GPU is lost") : false;

        var (exitCode, output, error) = _laptop.Answer("", "gpu", "core=150", "memory=1000", "max-clock=1695");

        Assert.Equal(1, exitCode);
        Assert.DoesNotContain("Undone", output);
        Assert.Contains("COULD NOT RESTORE core offset to 0 MHz (GPU is lost), max clock (left as it is", error);
        Assert.Equal((150, 200, 1695), (Core, Memory, _gpu.Cap));
    }

    [Fact]
    public void NothingToChangeNeedsNoTrial()
    {
        Assert.Contains("nothing to change", _laptop.Answer("", "gpu", "core=0", "memory=200").Output);
        Assert.Empty(_gpu.Writes);
    }

    [Fact]
    public void ResetClearsEverythingWithoutATrial()
    {
        _laptop.Answer("keep\n", "gpu", "core=150", "max-clock=1695");
        _gpu.Writes.Clear();

        Assert.Equal(0, _laptop.Run("gpu", "reset").ExitCode);

        Assert.Equal(["Core=0", "Memory=0", "cap=off"], _gpu.Writes);
        Assert.False(_laptop.Exists(FakeGpu.RememberedCap));
    }

    [Fact]
    public void ResetGoesOnAfterAFailureButKeepsTheCapForAWrongCoreOffset()
    {
        _laptop.Answer("keep\n", "gpu", "core=150", "max-clock=1695");
        _gpu.Intercept = write => write == "Core=0";

        var (exitCode, _, error) = _laptop.Run("gpu", "reset");

        Assert.Equal(1, exitCode);
        Assert.Contains("COULD NOT RESET core offset", error);
        Assert.Equal((150, 0, 1695), (Core, Memory, _gpu.Cap));
    }

    [Fact]
    public void ResetSkipsWhatTheDriverDoesNotSupport()
    {
        _gpu.OffsetError = Unsupported;

        var (exitCode, output, _) = _laptop.Run("gpu", "reset");

        Assert.Equal(0, exitCode);
        Assert.Contains("core offset: left alone, Not Supported", output);
        Assert.Equal(["cap=off"], _gpu.Writes);
    }

    [Fact]
    public void TheOverallResetIncludesTheGpuEvenWhenTheRestFails()
    {
        _laptop.Remove("sys/class/platform-profile");

        var (exitCode, _, error) = _laptop.Run("reset");

        Assert.Equal(1, exitCode);
        Assert.Contains("lenovo-wmi-gamezone", error);
        Assert.Equal(["Core=0", "Memory=0", "cap=off"], _gpu.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOverallResetWorksWithoutAnNvidiaGpuOrDriver(bool hasGpu)
    {
        _laptop.Gpu = null;
        if (!hasGpu)
            _laptop.Remove(FakeGpu.Device);

        var (exitCode, _, error) = _laptop.Run("reset");

        Assert.Equal((0, ""), (exitCode, error));
    }

    [Theory]
    [InlineData("gpu", "core=150", "max-clock=1695")]
    [InlineData("gpu", "reset")]
    [InlineData("reset")]
    public void DryRunWritesNothing(params string[] args)
    {
        var (exitCode, output, _) = _laptop.Run([.. args, "--dry-run"]);

        Assert.Equal(0, exitCode);
        Assert.Contains("core offset", output);
        Assert.Empty(_gpu.Writes);
    }

    [Theory]
    [InlineData("gpu", "core=150")]
    [InlineData("gpu", "reset")]
    [InlineData("reset")]
    public void AsksForRootBeforeTheFirstWrite(params string[] args)
    {
        _gpu.MayWrite = false;

        var (exitCode, _, error) = _laptop.Answer("keep\n", args);

        Assert.Equal(1, exitCode);
        Assert.Contains("needs root; run the same command with sudo", error);
        Assert.Empty(_gpu.Writes);
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("suspending")]
    public void StatusDoesNotWakeASleepingGpu(string state)
    {
        _laptop.Put($"{FakeGpu.Device}/power/runtime_status", state);

        Assert.Matches("GPU: +asleep", _laptop.Run("status").Output);
        using var json = JsonDocument.Parse(_laptop.Run("status", "--json").Output);

        Assert.True(json.RootElement.GetProperty("gpu").GetProperty("asleep").GetBoolean());
        Assert.StartsWith("asleep", json.RootElement.GetProperty("unavailable").GetProperty("gpu").GetString());
        Assert.Equal(0, _gpu.Opened);
    }

    [Fact]
    public void StatusShowsTheGpu()
    {
        _laptop.Answer("keep\n", "gpu", "max-clock=1695");

        var output = _laptop.Run("status").Output;
        using var json = JsonDocument.Parse(_laptop.Run("status", "--json").Output);
        var gpu = json.RootElement.GetProperty("gpu");

        Assert.Contains("NVIDIA GeForce RTX 4090 Laptop GPU, driver 580.10, 12.3 W (limit 150.0 W)", output);
        Assert.Contains("200 MHz (min -2000, max 6000)", output);
        Assert.Contains("last set to 1695 MHz by blackbook, which the driver cannot confirm (min 210, max 3105)", output);
        Assert.False(gpu.GetProperty("asleep").GetBoolean());
        Assert.Equal(200, gpu.GetProperty("memory").GetProperty("offset").GetInt32());
        Assert.Equal(-1000, gpu.GetProperty("core").GetProperty("min").GetInt32());
        Assert.Equal(1695, gpu.GetProperty("maxClock").GetProperty("lastSet").GetInt32());
        Assert.Equal(5, gpu.GetProperty("maxClock").GetProperty("choices").GetArrayLength());
    }

    [Fact]
    public void StatusSaysWhyThereIsNothingToShow()
    {
        _gpu.OffsetError = Unsupported;
        _gpu.Clocks = [];
        Assert.Matches("core offset +Not Supported\n +memory offset +Not Supported\n +max clock +the driver does not report", _laptop.Run("status").Output);

        _laptop.Gpu = null;
        Assert.Matches("GPU: +the NVIDIA driver is not installed", _laptop.Run("status").Output);
        Assert.Contains("GPU tuning is not possible: the NVIDIA driver is not installed.", _laptop.Run("gpu", "core=150").Error);

        // Only the audio device of a GPU is left.
        _laptop.Put($"{FakeGpu.Device}/class", "0x040300");
        Assert.Matches("GPU: +no NVIDIA GPU found", _laptop.Run("status").Output);
        Assert.Equal(1, _laptop.Run("gpu", "reset").ExitCode);
    }

    [Theory]
    [InlineData("gpu")]
    [InlineData("gpu", "core")]
    [InlineData("gpu", "reset", "core=0")]
    public void WrongUsageExitsWith2(params string[] args) => Assert.Equal(2, _laptop.Run(args).ExitCode);

    [Theory]
    [InlineData("gpu_nv_ctgp", true)]
    [InlineData("gpu_nv_ppab", true)]
    [InlineData("gpu_nv_bpl", true)]
    [InlineData("gpu_nv_cpu_boost", true)]
    [InlineData("gpu_nv_ac_offset", true)]
    [InlineData("gpu_temp", true)]
    [InlineData("cpu_temp", true)]
    [InlineData("gpu_mode", false)]
    [InlineData("dgpu_enable", false)]
    [InlineData("dgpu_boost_clk", false)]
    public void LimitsCoverTheFirmwareLimitsOfTheGpu(string name, bool offered)
    {
        _laptop.PutLimit(name, current: 1, min: 0, max: 3, step: 1, defaultValue: 1);

        Assert.Equal(offered ? 0 : 1, _laptop.Run("limits", $"{name}=2").ExitCode);
        Assert.Equal(offered ? "2" : "1", _laptop.Limit(name));
        Assert.Equal(offered, _laptop.Run("status").Output.Contains(name));
    }

    // Runs against whatever this machine has: the missing library must be a reason, not a crash.
    [Fact]
    public void TheRealLibraryFailsWithAReason()
    {
        if (File.Exists("/proc/driver/nvidia/version"))
            return;

        var error = Assert.Throws<GpuException>(() => Nvml.Open("0000:01:00.0"));

        Assert.True(error.Unsupported);
        Assert.Contains("NVIDIA driver", error.Message);
    }

    private sealed class BlockingReader : TextReader
    {
        public override string? ReadLine()
        {
            System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite);
            return null;
        }
    }
}
