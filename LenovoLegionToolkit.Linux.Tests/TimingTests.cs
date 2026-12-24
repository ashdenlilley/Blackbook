using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using LenovoLegionToolkit.Tuning;
using LenovoLegionToolkit.Tuning.Tests;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

/// <summary>The timed commands are real processes.</summary>
public sealed class TimingTests : IDisposable
{
    private const string Sensor = "sys/class/hwmon/hwmon3";

    private readonly FakeLaptop _laptop = FakeLaptop.Full("performance");
    private readonly string _file;
    private readonly string _log;

    public TimingTests()
    {
        _file = Path.Combine(_laptop.Root, "times.jsonl");
        _log = Path.Combine(_laptop.Root, "log");
        _laptop.Put("sys/class/power_supply/ADP0/online", "1");
        _laptop.Put($"{FakeLaptop.Battery}/status", "Not charging");
        _laptop.Put("sys/class/hwmon/hwmon1/name", "nvidia");
        _laptop.Put("sys/class/hwmon/hwmon1/temp1_input", "11000");
        _laptop.Put($"{Sensor}/name", "coretemp");
        _laptop.Put($"{Sensor}/temp1_label", "Package id 0");
        _laptop.Put($"{Sensor}/temp1_input", "50000");
    }

    public void Dispose() => _laptop.Dispose();

    private (int ExitCode, string Output, string Error) Time(string script, string[]? options = null, TimeProvider? time = null, CancellationToken stop = default, bool isRoot = false)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        string[] args = ["time", "--label", "a", "--file", _file, .. options ?? [], "--", "sh", "-c", script];
        return (Program.Run(args, _laptop, output, error, time: time, stop: stop, modeRun: new() { IsRoot = isRoot }), output.ToString(), error.ToString());
    }

    private TimedTest Saved => TimedTest.Load(_file).Single();

    [Fact]
    public void RunsThreeTimesAndPreparesWithoutTiming()
    {
        var (exitCode, output, _) = Time($"echo run >> {_log}; echo noise", ["--prepare", $"sleep 0.6 && echo prepare >> {_log}"]);

        Assert.Equal(0, exitCode);
        Assert.Equal(["prepare", "run", "prepare", "run", "prepare", "run"], File.ReadAllLines(_log));
        Assert.Equal(3, Saved.Runs.Count);
        Assert.All(Saved.Runs, r => Assert.InRange(r.Seconds, 0.0001, 0.5));
        Assert.All(Saved.Runs, r => Assert.Equal((50.0, null, 0), (r.StartCelsius!.Value, r.AverageCelsius, r.Samples)));
        Assert.Equal(["mains"], Saved.PowerSources);
        Assert.Equal(["performance"], Saved.PowerModes);
        Assert.DoesNotContain(output.Split('\n'), l => l == "noise");
        Assert.Contains("no reading", output);
        Assert.Empty(_laptop.Writes);
    }

    [Fact]
    public void ReadsThePackageWhileTheCommandRuns()
    {
        // Every wait of the sampler ends at once, so it reads many times.
        var temperature = _laptop.FullPath($"{Sensor}/temp1_input");
        var (exitCode, _, _) = Time($"echo 90000 > {temperature}.new; mv {temperature}.new {temperature}; sleep 0.3", ["--runs", "1"], new InstantTime());

        Assert.Equal(0, exitCode);
        var run = Assert.Single(Saved.Runs);
        Assert.Equal((50, 90), (run.StartCelsius, run.MaxCelsius));
        Assert.InRange(run.AverageCelsius!.Value, 50.1, 90);
        Assert.True(run.Samples > 5);
    }

    [Fact]
    public void ReportsAChangeOfPower()
    {
        var (exitCode, output, _) = Time($"echo low-power > {_laptop.FullPath(FakeLaptop.Profile)}/profile; echo Discharging > {_laptop.FullPath(FakeLaptop.Battery)}/status; echo 0 > {_laptop.FullPath("sys/class/power_supply/ADP0/online")}");

        Assert.Equal(0, exitCode);
        Assert.Contains("CHANGED: mains -> battery", output);
        Assert.Contains("CHANGED: performance -> low-power", output);
        Assert.Contains("WARNING: The power mode changed", output);
        Assert.Equal(["low-power"], Saved.Runs[1].PowerModes);
    }

    [Fact]
    public void SaysWhenThereIsNoSensor()
    {
        _laptop.Put($"{Sensor}/name", "k10temp");
        var (exitCode, output, _) = Time("true");

        Assert.Equal(0, exitCode);
        Assert.Contains("CPU temperature: not available. " + CpuTemperature.Unavailable, output);
        Assert.Null(Saved.Sensor);
        Assert.All(Saved.Runs, r => Assert.Null(r.StartCelsius));
    }

    [Fact]
    public void StopsAtTheFirstFailure()
    {
        var (exitCode, _, error) = Time($"echo run >> {_log}; echo broken >&2; [ $(wc -l < {_log}) -lt 2 ]");
        Assert.Equal(1, exitCode);
        Assert.Contains("Run 2 of 3 failed with exit code 1", error);
        Assert.Contains("broken", error);
        Assert.Equal(2, File.ReadAllLines(_log).Length);

        (exitCode, _, error) = Time($"echo run >> {_log}", ["--prepare", "exit 5"]);
        Assert.Equal(1, exitCode);
        Assert.Contains("The preparation of run 1 failed with exit code 5", error);
        Assert.Equal(2, File.ReadAllLines(_log).Length);
        Assert.Empty(TimedTest.Load(_file));
    }

    [Fact]
    public void KeepsCompleteRunsWhenStopped()
    {
        using var stop = new CancellationTokenSource();
        // The second run ends the way Ctrl+C ends it, a moment before this process hears of it.
        var watcher = new Thread(() =>
        {
            while (!File.Exists(_log) || File.ReadAllLines(_log).Length < 2)
                Thread.Sleep(5);
            Thread.Sleep(100);
            stop.Cancel();
        });
        watcher.Start();
        var (exitCode, output, error) = Time($"echo run >> {_log}; [ $(wc -l < {_log}) -lt 2 ] || kill -INT $$", stop: stop.Token);
        watcher.Join();

        Assert.Equal((1, ""), (exitCode, error));
        Assert.Contains("PARTIAL", output);
        Assert.True(Saved.Partial);
        Assert.Single(Saved.Runs);
    }

    [Fact]
    public void DoesNotWaitForAServerThatTheCommandLeavesBehind()
    {
        var clock = Stopwatch.StartNew();
        var (exitCode, _, _) = Time($"sleep 20 & echo $! > {_log}", ["--runs", "1"]);
        try
        {
            Assert.Equal(0, exitCode);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
        }
        finally
        {
            Process.GetProcessById(int.Parse(File.ReadAllText(_log))).Kill();
        }
    }

    [Fact]
    public void AnEndlessOutputDoesNotBlockTheCommand()
    {
        Assert.Equal(0, Time("head -c 3000000 /dev/zero; head -c 3000000 /dev/zero >&2; yes | head -1; cat", ["--runs", "1"]).ExitCode);
        // 141 is a death by the broken pipe, as in a terminal.
        Assert.Contains("exit code 141", Time("bash -c 'yes | head -1; exit ${PIPESTATUS[0]}'", ["--runs", "1"]).Error);
    }

    [Fact]
    public void RefusesAsRootAndUnknownCommands()
    {
        var (exitCode, _, error) = Time($"touch {_log}", isRoot: true);
        Assert.Equal(1, exitCode);
        Assert.Contains("as root", error);
        Assert.False(File.Exists(_log));

        var errors = new StringWriter();
        Assert.Equal(1, Program.Run(["time", "--label", "a", "--prepare", $"touch {_log}", "--", "blackbook-no-such-command"], _laptop, errors, errors, modeRun: new() { IsRoot = false }));
        Assert.Contains("command not found", errors.ToString());
        Assert.False(File.Exists(_log));
        Assert.NotNull(Elevation.Refusal(["time"], "1000"));
    }

    [Fact]
    public void ComparesTests()
    {
        Time("true", ["--runs", "1"]);
        Time("exit 0", ["--runs", "1"]);

        var (exitCode, output, _) = _laptop.Run("compare-times", "a", "--file", _file);

        Assert.Equal(0, exitCode);
        Assert.Contains("NOT comparable", output);
    }

    [Theory]
    [InlineData("time")]
    [InlineData("time", "--label", "a")]
    [InlineData("time", "--label", "a", "--")]
    [InlineData("time", "--label", "a", "true")]
    [InlineData("time", "--", "true")]
    [InlineData("time", "--label", "a", "--runs", "0", "--", "true")]
    [InlineData("time", "--label", "a", "--dry-run", "--", "true")]
    [InlineData("compare-times")]
    [InlineData("compare-times", "a", "--file")]
    public void RejectsWrongUsage(params string[] args) => Assert.Equal(2, _laptop.Run(args).ExitCode);
}
