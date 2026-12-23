using System;
using System.Linq;
using System.Text.Json;

namespace LenovoLegionToolkit.Linux.App;

/// <summary>A setting as the command line tool reports it. Null means that it reports nothing.</summary>
public sealed record Reading(int? Value, int? Min = null, int? Max = null, int? Step = null, int? Default = null);

/// <param name="Reason">Why something is missing, in the words of the command line tool.</param>
public sealed record GpuReading(string? Name, string? State, Reading? Core, Reading? Memory, Reading? MaxClock, string? Reason);

public sealed record VoltageReading(Reading? Offset, string? Reason);

/// <summary>Turns the JSON of the command line tool into what the window shows.</summary>
public static class StatusJson
{
    private const string Unreadable = "blackbook gave no readable answer.";

    public static GpuReading Gpu(string json)
    {
        if (Parse<Status>(json) is not { Unavailable: not null } status)
            return new(null, null, null, null, null, Unreadable);

        var reasons = status.Unavailable.Where(u => u.Key.StartsWith("gpu", StringComparison.Ordinal)).Select(u => $"{char.ToUpperInvariant(u.Value[0])}{u.Value[1..]}.").ToList();
        if (status.Gpu is { Asleep: true })
            reasons.Add("Start a program that uses the GPU, then read again.");
        var reason = reasons.Count == 0 ? null : string.Join(Environment.NewLine, reasons);

        if (status.Gpu is not { } gpu)
            return new(null, null, null, null, null, reason ?? Unreadable);

        return new(
            gpu.Name,
            gpu.Watts is { } watts ? FormattableString.Invariant($"{watts:0.0} W") + (gpu.LimitWatts is { } limit ? FormattableString.Invariant($" of {limit:0} W") : "") : null,
            Offset(gpu.Core),
            Offset(gpu.Memory),
            gpu.MaxClock is { Choices.Count: > 0 } cap ? new(cap.LastSet, cap.Choices[0], cap.Choices[^1], EvenStep(cap)) : null,
            reason);

        static Reading? Offset(OffsetStatus? o) => o is null ? null : new(o.Offset, o.Min, o.Max);
    }

    public static VoltageReading Voltage(string json)
    {
        if (Parse<CpuVoltageState>(json) is not { Problems: not null } state)
            return new(null, Unreadable);
        if (state.Problems.Count > 0)
            return new(null, string.Join(Environment.NewLine, state.Problems));
        if (state is not { CoreMillivolts: { } core, CacheMillivolts: { } cache })
            return new(null, "blackbook did not report an offset.");

        // Both share one supply that follows the higher request, and each may only go one step below its own offset.
        return new(new(Math.Max(core, cache), Math.Max(state.LowestMillivolts, Math.Max(core, cache) - state.MaxStepMillivolts), 0), null);
    }

    private static T? Parse<T>(string json) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The driver only takes clocks from its list. An uneven list has no step; the command then names the nearest clocks.</summary>
    private static int? EvenStep(MaxClockStatus cap)
    {
        var steps = cap.Choices.Zip(cap.Choices.Skip(1), (a, b) => b - a).Distinct().ToArray();
        return steps.Length == 1 ? steps[0] : null;
    }
}
