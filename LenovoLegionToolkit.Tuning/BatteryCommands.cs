using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LenovoLegionToolkit.Tuning;

/// <summary>The "measure" and "compare" commands, shared by the Windows and Linux command line tools. They return the exit code.</summary>
public static class BatteryCommands
{
    public const int DefaultMinutes = 15;

    public static string DefaultFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "blackbook-measurements.jsonl");

    /// <param name="stop">Ends the run early; what was measured until then is kept as a partial run.</param>
    public static async Task<int> MeasureAsync(Func<BatteryReading> read, string label, int minutes, string? file,
        TextWriter output, TextWriter error, TimeProvider? time = null, CancellationToken stop = default)
    {
        file ??= DefaultFile;
        try
        {
            var first = read();
            var refusal = first switch
            {
                { OnAc: true } => "The AC adapter is connected. Unplug it to measure the battery drain.",
                { OnAc: null } => "Cannot tell whether the laptop runs on battery, so nothing was measured.",
                { DischargeWatts: null } => "The battery does not report its power draw right now. If it was just unplugged, try again in a minute.",
                _ => null
            };
            if (refusal is not null)
            {
                error.WriteLine(refusal);
                return 1;
            }

            // Fails now instead of after the run.
            File.AppendAllText(file, "");

            output.WriteLine($"Measuring for {minutes} min. Leave the laptop alone; Ctrl+C stops early.");

            var measurement = new BatteryMeasurement(read, time ?? TimeProvider.System);
            if (await measurement.RunAsync(first, label, minutes, stop).ConfigureAwait(false) is not { } run)
            {
                error.WriteLine(measurement.StoppedByAc
                    ? "The AC adapter was connected during the run, so the run is not valid. Nothing was saved."
                    : "The battery gave no usable reading during the run. Nothing was saved.");
                return 1;
            }

            Print([run], output);
            run.Append(file);
            output.WriteLine($"Saved to {file}");
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error.WriteLine(e.Message);
            return 1;
        }
    }

    /// <summary>Shows every run that has one of the labels.</summary>
    public static int Compare(IReadOnlyCollection<string> labels, IReadOnlyCollection<string> files, TextWriter output, TextWriter error)
    {
        try
        {
            var all = (files.Count > 0 ? files : [DefaultFile]).SelectMany(BatteryRun.Load).ToArray();
            if (ResultTable.Select(all, labels, r => r.Label, error) is not { } runs)
                return 1;

            Print(runs, output);
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            error.WriteLine(e.Message);
            return 1;
        }
    }

    private static void Print(IReadOnlyList<BatteryRun> runs, TextWriter output)
    {
        ResultTable.Print(runs, output,
            ("Run", r => r.Label),
            ("System", r => r.Os),
            ("Started", r => Text($"{r.StartedAt:yyyy-MM-dd HH:mm}")),
            ("Status", r => r.Partial ? "PARTIAL, stopped early" : "complete"),
            ("Measured", r => Text($"{r.MeasuredMinutes:0.0} min")),
            ("Samples", r => Text($"{r.Samples}, {r.MissingSamples} missing")),
            ("Sleep or clock", r => r.Gaps == 0 ? "no gaps" : Text($"{r.Gaps} gap(s) left out")),
            ("Average", r => Text($"{r.AverageWatts:0.0} W")),
            ("Spread", r => Text($"+-{r.DeviationWatts:0.0} W ({r.MinWatts:0.0} to {r.MaxWatts:0.0})")),
            ("Energy used", r => Text($"{r.EnergyWh:0.00} Wh")),
            ("Charge", r => r is { StartPercent: { } start, EndPercent: { } end } ? Text($"{start:0}% to {end:0}%") : "not reported"),
            ("Full battery", r => r.FullWh is { } full ? Text($"{full:0.0} Wh") : "not reported"),
            ("Would last", r => r.HoursPerCharge is { } hours ? Text($"{hours:0.0} h") : "unknown"),
            ("Capacity check", r => r.CapacityWatts is { } watts
                ? Text($"{watts:0.0} W, {(r.CapacityAgrees == true ? "agrees" : "DISAGREES")}")
                : "not possible"));

        static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
    }
}
