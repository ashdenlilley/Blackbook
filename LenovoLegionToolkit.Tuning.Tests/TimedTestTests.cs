using System;
using System.IO;
using System.Linq;
using Xunit;

namespace LenovoLegionToolkit.Tuning.Tests;

public sealed class TimedTestTests : IDisposable
{
    private readonly string _file = Path.GetTempFileName();

    public void Dispose() => File.Delete(_file);

    private static TimedRun Run(double seconds, string source = "mains", string mode = "performance") => new(seconds, 45, 80, 95, 9, [source], [mode]);

    private static TimedTest Test(string label, params TimedRun[] runs) =>
        new(label, "Some OS", new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), ["cargo", "build"], "cargo clean", false, "sensor A", runs);

    private (int ExitCode, string Output, string Error) Compare(params TimedTest[] tests)
    {
        foreach (var test in tests)
            test.Append(_file);
        var output = new StringWriter();
        var error = new StringWriter();
        return (TimeCommands.Compare([.. tests.Select(t => t.Label).Distinct()], [_file], output, error), output.ToString(), error.ToString());
    }

    [Fact]
    public void TheMedianIgnoresOneSlowRun()
    {
        Assert.Equal(61, Test("a", Run(61), Run(300), Run(60)).MedianSeconds);
        Assert.Equal(60.5, Test("a", Run(61), Run(60)).MedianSeconds);
    }

    [Fact]
    public void ComparesEqualTestsWithoutAWarning()
    {
        var (exitCode, output, _) = Compare(Test("linux", Run(60), Run(61), Run(66)), Test("windows", Run(70)));

        Assert.Equal(0, exitCode);
        Assert.Matches(@"Median: +61\.00 s +70\.00 s", output);
        Assert.Contains("60.00 to 66.00 s (9.8%)", output);
        Assert.DoesNotContain("WARNING", output);
    }

    [Fact]
    public void WarnsAboutEverythingThatDiffers()
    {
        var a = Test("a", Run(60));

        Warns(a with { Label = "b", Command = ["cargo", "build", "--release"] }, "NOT comparable");
        Warns(a with { Label = "b", Command = ["cargo build"] }, "NOT comparable");
        Warns(a with { Label = "b", Prepare = null }, "preparations differ");
        Warns(a with { Label = "b", Sensor = "sensor B" }, "different sensors");
        Warns(Test("b", Run(60, source: "battery")), "power source is not the same");
        Warns(Test("b", Run(60, mode: "balanced")), "power mode is not the same");
        Warns(Test("b", Run(60) with { PowerSources = [] }), "power source is not the same everywhere, or unknown");
        Warns(Test("b", Run(60), Run(60, mode: "balanced"), Run(60)), "power mode changed during a test");
        Warns(Test("b", Run(60) with { PowerSources = ["mains", "battery", "mains"] }), "power source changed during a test");

        void Warns(TimedTest b, string text)
        {
            File.WriteAllText(_file, "");
            var (exitCode, output, _) = Compare(a, b);
            Assert.Equal(0, exitCode);
            Assert.Single(output.Split('\n'), l => l.StartsWith("WARNING") && l.Contains(text));
        }
    }

    [Fact]
    public void RefusesAFileOfTheOtherKind()
    {
        new BatteryRun("a", "os", default, false, 1, 1, 0, 0, 1, 1, 1, 1, 1, null, null, null, null).Append(_file);
        Assert.Throws<InvalidDataException>(() => TimedTest.Load(_file));

        var (exitCode, _, error) = Compare(Test("a", Run(1)));
        Assert.Equal(1, exitCode);
        Assert.Contains("line 1 is not a timed test", error);
    }

    [Fact]
    public void AnUnknownFirmwareModeHasNoName()
    {
        Assert.Equal("performance", TimeCommands.PowerModeName(3));
        Assert.Equal("custom", TimeCommands.PowerModeName(255));
        Assert.Null(TimeCommands.PowerModeName(0));
    }
}
