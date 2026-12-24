using System;
using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Tuning;

/// <summary>A command that was timed several times, stored as one line of JSON.</summary>
/// <param name="Prepare">What ran before each run without being timed.</param>
/// <param name="Partial">Stopped early by the user; only complete runs are in it.</param>
/// <param name="Sensor">Where the temperatures come from; null when there was no source.</param>
public sealed record TimedTest(
    string Label,
    string Os,
    DateTimeOffset StartedAt,
    IReadOnlyList<string> Command,
    string? Prepare,
    bool Partial,
    string? Sensor,
    IReadOnlyList<TimedRun> Runs)
{
    public double MedianSeconds
    {
        get
        {
            var sorted = Runs.Select(r => r.Seconds).Order().ToArray();
            return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
        }
    }

    public double MinSeconds => Runs.Min(r => r.Seconds);
    public double MaxSeconds => Runs.Max(r => r.Seconds);
    public double? AverageCelsius => Runs.Average(r => r.AverageCelsius);
    public double? MaxCelsius => Runs.Max(r => r.MaxCelsius);

    /// <summary>In the order they were seen; more than one means that it changed during the test.</summary>
    public IReadOnlyList<string> PowerSources => WithoutRepeats(Runs.SelectMany(r => r.PowerSources));
    public IReadOnlyList<string> PowerModes => WithoutRepeats(Runs.SelectMany(r => r.PowerModes));

    public string CommandLine => string.Join(' ', Command.Select(a => a.Length == 0 || a.Contains(' ') ? $"\"{a}\"" : a));

    public void Append(string path) => JsonLines.Append(path, this);

    public static IReadOnlyList<TimedTest> Load(string path) => JsonLines.Load<TimedTest>(path, "timed test");

    private static List<string> WithoutRepeats(IEnumerable<string> values)
    {
        var result = new List<string>();
        foreach (var value in values)
            if (result.LastOrDefault() != value)
                result.Add(value);
        return result;
    }
}

/// <param name="StartCelsius">Right before the command started. It is in neither the average nor the maximum.</param>
/// <param name="Samples">Temperatures read while the command ran.</param>
/// <param name="PowerSources">"mains" or "battery", from the start to the end; empty when it was never reported.</param>
/// <param name="PowerModes">The power modes from the start to the end; empty when they were never reported.</param>
public sealed record TimedRun(
    double Seconds,
    double? StartCelsius,
    double? AverageCelsius,
    double? MaxCelsius,
    int Samples,
    IReadOnlyList<string> PowerSources,
    IReadOnlyList<string> PowerModes);
