using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace LenovoLegionToolkit.Tuning.Tests;

public sealed class BatteryMeasurementTests : IDisposable
{
    private readonly InstantTime _time = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly string _file = Path.GetTempFileName();
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    public void Dispose() => File.Delete(_file);

    /// <summary>Runs with six samples per minute. Reading 0 is the one before the start; the battery drains at 36 W, 0.1 Wh per sample.</summary>
    private async Task<(int ExitCode, BatteryRun? Run)> Measure(Func<int, BatteryReading, BatteryReading>? script = null, int minutes = 2, string label = "idle")
    {
        var index = 0;
        var exitCode = await BatteryCommands.MeasureAsync(() =>
        {
            var reading = new BatteryReading(false, 36, 80 - index / 10.0, 100);
            reading = script?.Invoke(index, reading) ?? reading;
            index++;
            return reading;
        }, label, minutes, _file, _output, _error, _time, _stop.Token);
        return (exitCode, BatteryRun.Load(_file).LastOrDefault());
    }

    [Fact]
    public async Task CalculatesTheStatistics()
    {
        var (exitCode, run) = await Measure((i, r) => r with { DischargeWatts = i % 2 == 0 ? 30 : 42 });

        Assert.Equal(0, exitCode);
        Assert.NotNull(run);
        Assert.Equal((12, 0, 0, false), (run.Samples, run.MissingSamples, run.Gaps, run.Partial));
        Assert.Equal(2, run.MeasuredMinutes, 6);
        Assert.Equal(36, run.AverageWatts, 6);
        Assert.Equal(6, run.DeviationWatts, 6);
        Assert.Equal((30, 42), (run.MinWatts, run.MaxWatts));
        Assert.Equal(1.2, run.EnergyWh, 6);
        Assert.Equal(100 / 36.0, run.HoursPerCharge!.Value, 6);
        Assert.Equal(80, run.StartPercent!.Value, 6);
        Assert.Equal(78.8, run.EndPercent!.Value, 6);
        Assert.Equal(36, run.CapacityWatts!.Value, 6);
        Assert.True(run.CapacityAgrees);
    }

    [Fact]
    public async Task SaysWhenTheCapacityDisagrees()
    {
        var (_, run) = await Measure((_, r) => r with { DischargeWatts = 30 });

        Assert.False(run!.CapacityAgrees);
        Assert.Contains("36.0 W, DISAGREES", _output.ToString());
    }

    [Fact]
    public async Task DoesNotCheckAgainstACoarseCapacity()
    {
        var (_, run) = await Measure((i, r) => r with { RemainingWh = 80 - i / 4 });

        Assert.Null(run!.CapacityWatts);
        Assert.Contains("not possible", _output.ToString());
    }

    [Theory]
    [InlineData(true, "Unplug")]
    [InlineData(null, "Cannot tell")]
    public async Task RefusesToStartWhenNotOnBattery(bool? onAc, string message)
    {
        var (exitCode, run) = await Measure((_, r) => r with { OnAc = onAc });

        Assert.Equal((1, null), (exitCode, run));
        Assert.Contains(message, _error.ToString());
        Assert.Empty(_output.ToString());
    }

    [Fact]
    public async Task DropsTheRunWhenAcIsConnected()
    {
        var reads = 0;
        var (exitCode, run) = await Measure((i, r) => r with { OnAc = (reads = i) >= 5 });

        Assert.Equal((1, null), (exitCode, run));
        Assert.Equal(5, reads);
        Assert.Contains("not valid", _error.ToString());
        Assert.DoesNotContain("Average", _output.ToString());
    }

    [Fact]
    public async Task LeavesMissingAndZeroReadingsOut()
    {
        var (_, run) = await Measure((i, r) => i switch
        {
            3 => new(null, null, null, null),
            4 => r with { DischargeWatts = 0 },
            5 => r with { DischargeWatts = -36 },
            6 => r with { OnAc = null },
            _ => r
        });

        Assert.Equal((8, 4, 0), (run!.Samples, run.MissingSamples, run.Gaps));
        Assert.Equal(80 / 60.0, run.MeasuredMinutes, 6);
        Assert.Equal(36, run.AverageWatts, 6);
        Assert.Equal(36, run.MinWatts);
        Assert.Equal(0.8, run.EnergyWh, 6);
        Assert.Equal(36, run.CapacityWatts!.Value, 6);
        Assert.Contains("8, 4 missing", _output.ToString());
    }

    [Fact]
    public async Task SavesNothingWithoutAUsableSample()
    {
        var (exitCode, run) = await Measure((_, r) => r with { DischargeWatts = 0 });

        Assert.Equal((1, null), (exitCode, run));
        Assert.Contains("no usable reading", _error.ToString());
    }

    [Theory]
    [InlineData(true)] // Windows
    [InlineData(false)] // Linux
    public async Task LeavesSleepOut(bool timestampRuns)
    {
        var asleep = 0;
        var (_, run) = await Measure((i, r) =>
        {
            if (i == 6)
            {
                _time.Sleep(TimeSpan.FromHours(1), timestampRuns);
                asleep = 5;
            }
            return r with { DischargeWatts = i == 6 ? 200 : 36, RemainingWh = r.RemainingWh - asleep };
        }, minutes: 5);

        Assert.Equal((29, 1, 1), (run!.Samples, run.MissingSamples, run.Gaps));
        Assert.Equal(290 / 60.0, run.MeasuredMinutes, 6);
        Assert.Equal(36, run.AverageWatts, 6);
        Assert.Equal(36, run.CapacityWatts!.Value, 6);
        Assert.Contains("1 gap(s) left out", _output.ToString());
    }

    [Fact]
    public async Task IgnoresAClockThatIsSetBack()
    {
        var (_, run) = await Measure((i, r) =>
        {
            if (i == 6)
                _time.Sleep(TimeSpan.FromHours(-1), timestampRuns: false);
            return r;
        });

        Assert.Equal((12, 0, 0), (run!.Samples, run.MissingSamples, run.Gaps));
        Assert.Equal(2, run.MeasuredMinutes, 6);
    }

    [Fact]
    public async Task KeepsAPartialRunWhenStopped()
    {
        var (exitCode, run) = await Measure((i, r) =>
        {
            if (i == 4)
                _stop.Cancel();
            return r;
        });

        Assert.Equal(0, exitCode);
        Assert.True(run!.Partial);
        Assert.Equal((4, 0), (run.Samples, run.MissingSamples));
        Assert.Contains("PARTIAL", _output.ToString());
    }

    [Fact]
    public async Task ResultsRoundTripAndCompareSideBySide()
    {
        var (_, first) = await Measure(label: "Windows, 60 Hz");
        var (_, second) = await Measure((_, r) => r with { FullWh = null, RemainingWh = null, DischargeWatts = 18 }, label: "Linux");
        var other = new BatteryRun("x", "y", new(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(10)), true, 1.25, 2, 3, 4, 5.5, 6, 7, 8, 9, 10, 11, 12, 13);
        other.Append(_file);

        Assert.Equal([first!, second!, other], BatteryRun.Load(_file));
        Assert.Null(second!.HoursPerCharge);

        _output.GetStringBuilder().Clear();
        Assert.Equal(0, BatteryCommands.Compare(["Linux", "Windows, 60 Hz"], [_file], _output, _error));
        var average = _output.ToString().Split('\n').Single(l => l.StartsWith("Average:"));
        Assert.Matches("36.0 W +18.0 W", average);

        Assert.Equal(1, BatteryCommands.Compare(["Linux", "nope"], [_file], _output, _error));
        Assert.Contains("No run is labelled nope. Labels: Windows, 60 Hz, Linux, x", _error.ToString());
        Assert.Equal(1, BatteryCommands.Compare(["Linux"], [_file], _output, _error));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"label\":\"cut o")]
    public async Task NamesTheLineThatIsNotAMeasurement(string line)
    {
        await Measure();
        File.AppendAllText(_file, line);

        Assert.Equal(1, BatteryCommands.Compare(["idle"], [_file], _output, _error));
        Assert.Contains("line 2 is not a measurement", _error.ToString());
    }

    [Fact]
    public void ConvertsWindowsReadings()
    {
        const uint acOnLine = 1, discharging = 2, charging = 4;

        Assert.Equal(new(false, 23.45, 60, 99.9), BatteryReading.FromWindows(discharging, 60000, -23450, 99900));
        Assert.Equal(new(true, -50, 60, 99.9), BatteryReading.FromWindows(acOnLine | charging, 60000, 50000, 99900));
        Assert.True(BatteryReading.FromWindows(acOnLine | discharging, 60000, -5000, 99900).OnAc);
        Assert.Equal(new(false, null, null, null), BatteryReading.FromWindows(discharging, uint.MaxValue, int.MinValue, uint.MaxValue));
    }
}
