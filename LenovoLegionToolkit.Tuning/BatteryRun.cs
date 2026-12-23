using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace LenovoLegionToolkit.Tuning;

/// <summary>The result of one measurement, stored as one line of JSON. Missing time is part of no figure.</summary>
/// <param name="Partial">Stopped early by the user.</param>
/// <param name="MissingSamples">Samples without a usable reading, including those discarded because of a gap.</param>
/// <param name="Gaps">Times the laptop slept or its clock jumped forward.</param>
/// <param name="CapacityWatts">Average drain according to the remaining capacity; null when it is not reported or too coarse.</param>
public sealed record BatteryRun(
    string Label,
    string Os,
    DateTimeOffset StartedAt,
    bool Partial,
    double MeasuredMinutes,
    int Samples,
    int MissingSamples,
    int Gaps,
    double AverageWatts,
    double DeviationWatts,
    double MinWatts,
    double MaxWatts,
    double EnergyWh,
    double? FullWh,
    double? StartPercent,
    double? EndPercent,
    double? CapacityWatts)
{
    private const double CapacityTolerance = 0.1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    public double? HoursPerCharge => FullWh / AverageWatts;

    public bool? CapacityAgrees => CapacityWatts is { } watts ? Math.Abs(watts - AverageWatts) <= CapacityTolerance * AverageWatts : null;

    public void Append(string path) => File.AppendAllText(path, JsonSerializer.Serialize(this, JsonOptions) + "\n");

    public static IReadOnlyList<BatteryRun> Load(string path) => File.ReadAllLines(path)
        .Select((line, index) => (line, number: index + 1))
        .Where(l => !string.IsNullOrWhiteSpace(l.line))
        .Select(l =>
        {
            try
            {
                return JsonSerializer.Deserialize<BatteryRun>(l.line, JsonOptions) ?? throw new JsonException();
            }
            catch (JsonException)
            {
                throw new InvalidDataException($"{path}: line {l.number} is not a measurement.");
            }
        })
        .ToArray();
}
