using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace LenovoLegionToolkit.Tuning;

/// <summary>The "time" and "compare-times" commands, shared by the Windows and Linux command line tools. They return the exit code.</summary>
public static class TimeCommands
{
    public const int DefaultRuns = 3;

    private const string Unavailable = "not available";

    // The command may end before this process has seen the same Ctrl+C.
    private static readonly TimeSpan InterruptDelay = TimeSpan.FromMilliseconds(500);

    public static string DefaultFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "blackbook-times.jsonl");

    /// <param name="prepare">Runs in the shell of the system before each run.</param>
    /// <param name="start">Replaces <see cref="Process.Start(ProcessStartInfo)"/>.</param>
    /// <param name="stop">Ctrl+C, which the command receives by itself. Complete runs are kept as a partial test.</param>
    public static async Task<int> TimeAsync(IMachine machine, string label, IReadOnlyList<string> command, int runs, string? prepare, string? file,
        TextWriter output, TextWriter error, TimeProvider? time = null, Func<ProcessStartInfo, Process>? start = null, CancellationToken stop = default)
    {
        file ??= DefaultFile;
        time ??= TimeProvider.System;
        var timer = new TimedCommand(machine, time, start ?? (info => Process.Start(info)!));
        var test = new TimedTest(label, RuntimeInformation.OSDescription, time.GetLocalNow(), command, prepare, false, machine.Sensor, []);
        try
        {
            // Fails now instead of after the runs.
            File.AppendAllText(file, "");

            output.WriteLine($"Running {runs} time(s): {test.CommandLine}");
            output.WriteLine("Its output is not shown, because drawing it would take time as well. Leave the laptop alone; Ctrl+C stops.");
            if (machine.Sensor is null)
                output.WriteLine($"CPU temperature: not available. {machine.SensorProblem}");

            var done = new List<TimedRun>();
            for (var number = 1; number <= runs && !stop.IsCancellationRequested; number++)
            {
                if (prepare is not null)
                {
                    var preparation = await timer.RunAsync(Shell(prepare)).ConfigureAwait(false);
                    if (await IsInterruptedAsync(preparation).ConfigureAwait(false))
                        break;
                    if (preparation.ExitCode != 0)
                        return Failed($"The preparation of run {number}", preparation);
                }

                var result = await timer.RunAsync(new(command[0], command.Skip(1))).ConfigureAwait(false);
                if (await IsInterruptedAsync(result).ConfigureAwait(false))
                    break;
                if (result.ExitCode != 0)
                    return Failed($"Run {number} of {runs}", result);

                done.Add(result.Run);
                output.WriteLine(Text($"Run {number} of {runs}: {result.Run.Seconds:0.00} s") + (result.Run is { AverageCelsius: { } average, MaxCelsius: { } most }
                    ? Text($", CPU {average:0} C on average, {most:0} C at most")
                    : ""));
            }

            if (done.Count == 0)
            {
                error.WriteLine("Stopped before the first run was complete. Nothing was saved.");
                return 1;
            }

            test = test with { Runs = done, Partial = done.Count < runs };
            output.WriteLine();
            Print([test], output);
            test.Append(file);
            output.WriteLine($"Saved to {file}");
            return test.Partial ? 1 : 0;
        }
        catch (Win32Exception e)
        {
            error.WriteLine($"Cannot start the command: {e.Message}. Nothing was saved.");
            return 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error.WriteLine(e.Message);
            return 1;
        }

        async Task<bool> IsInterruptedAsync(TimedCommand.Result result)
        {
            if (result.ExitCode != 0 && !stop.IsCancellationRequested)
                await Task.Delay(InterruptDelay, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return stop.IsCancellationRequested;
        }

        int Failed(string what, TimedCommand.Result result)
        {
            error.WriteLine($"{what} failed with exit code {result.ExitCode}. The test was stopped and nothing was saved.");
            if (result.Tail.Length > 0)
                error.WriteLine($"The end of its output:{Environment.NewLine}{result.Tail}");
            return 1;
        }
    }

    /// <summary>Shows every test that has one of the labels, and what makes them hard to compare.</summary>
    public static int Compare(IReadOnlyCollection<string> labels, IReadOnlyCollection<string> files, TextWriter output, TextWriter error)
    {
        try
        {
            var all = (files.Count > 0 ? files : [DefaultFile]).SelectMany(TimedTest.Load).ToArray();
            if (all.Any(t => t.Runs.Count == 0))
                throw new InvalidDataException("A test in these files has no runs.");
            if (ResultTable.Select(all, labels, t => t.Label, error) is not { } tests)
                return 1;

            Print(tests, output);
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            error.WriteLine(e.Message);
            return 1;
        }
    }

    /// <summary>The same names as on Linux for what GetSmartFanMode of the Lenovo firmware returns.</summary>
    public static string? PowerModeName(int firmwareMode) => firmwareMode switch
    {
        1 => "low-power",
        2 => "balanced",
        3 => "performance",
        224 => "max-power",
        255 => "custom",
        _ => null
    };

    private static ProcessStartInfo Shell(string command) => OperatingSystem.IsWindows()
        ? new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /s /c \"{command}\"")
        : new("/bin/sh", ["-c", command]);

    private static void Print(IReadOnlyList<TimedTest> tests, TextWriter output)
    {
        ResultTable.Print(tests, output,
            ("Test", t => t.Label),
            ("System", t => t.Os),
            ("Started", t => Text($"{t.StartedAt:yyyy-MM-dd HH:mm}")),
            ("Command", t => t.CommandLine),
            ("Prepared with", t => t.Prepare ?? "nothing"),
            ("Status", t => t.Partial ? "PARTIAL, stopped early" : "complete"),
            ("Median", t => Text($"{t.MedianSeconds:0.00} s")),
            ("Spread", t => t.Runs.Count == 1
                ? "unknown, only one run"
                : Text($"{t.MinSeconds:0.00} to {t.MaxSeconds:0.00} s ({(t.MaxSeconds - t.MinSeconds) / t.MedianSeconds * 100:0.0}%)")),
            ("Runs", t => $"{string.Join(", ", t.Runs.Select(r => Text($"{r.Seconds:0.00}")))} s"),
            ("CPU average", t => Celsius(t, t.AverageCelsius)),
            ("CPU maximum", t => Celsius(t, t.MaxCelsius)),
            ("CPU at starts", t => t.Sensor is null ? Unavailable : string.Join(", ", t.Runs.Select(r => Celsius(t, r.StartCelsius)))),
            ("CPU sensor", t => t.Sensor ?? Unavailable),
            ("Power source", t => Seen(t.PowerSources)),
            ("Power mode", t => Seen(t.PowerModes)));

        Warn(tests.Any(t => t.PowerSources.Count > 1), "The power source changed during a test. Do not trust that test.");
        Warn(tests.Any(t => t.PowerModes.Count > 1), "The power mode changed during a test. Do not trust that test.");
        Warn(Differ(t => string.Join('\0', t.Command)), "The commands differ, so these times are NOT comparable.");
        Warn(Differ(t => t.Prepare), "The preparations differ. The times are only comparable if both do the same.");
        Warn(DifferOrUnknown(t => t.PowerSources), "The power source is not the same everywhere, or unknown. Times on battery and on mains are not comparable.");
        Warn(DifferOrUnknown(t => t.PowerModes), "The power mode is not the same everywhere, or unknown. Times in different modes are not comparable.");
        Warn(tests.Select(t => t.Sensor).OfType<string>().Distinct().Count() > 1, "The temperatures come from different sensors. Only a clear difference means something.");

        bool Differ(Func<TimedTest, string?> value) => tests.Select(value).Distinct().Count() > 1;

        // One test alone is only checked for changes.
        bool DifferOrUnknown(Func<TimedTest, IReadOnlyList<string>> seen) =>
            tests.Count > 1 && (tests.Any(t => seen(t).Count == 0) || Differ(t => seen(t)[0]));

        void Warn(bool applies, string text)
        {
            if (applies)
                output.WriteLine($"WARNING: {text}");
        }

        static string Seen(IReadOnlyList<string> values) => values.Count switch
        {
            0 => "unknown",
            1 => values[0],
            _ => $"CHANGED: {string.Join(" -> ", values)}"
        };
    }

    // A sensor without a value: every reading failed, or the command was over before the first one.
    private static string Celsius(TimedTest test, double? value) =>
        value is { } celsius ? Text($"{celsius:0} C") : test.Sensor is null ? Unavailable : "no reading";

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
