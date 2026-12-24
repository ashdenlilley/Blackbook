using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LenovoLegionToolkit.Tuning;

/// <summary>Runs a command once and watches the machine meanwhile.</summary>
/// <param name="start">Starts a process; Linux needs more than <see cref="Process.Start(ProcessStartInfo)"/>.</param>
public sealed class TimedCommand(IMachine machine, TimeProvider time, Func<ProcessStartInfo, Process> start)
{
    /// <summary>Seldom enough to cost the command nothing that could be measured.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    // The power source and mode may each ask the firmware, so they are read less often.
    private const int TicksPerPowerReading = 5;

    /// <param name="Tail">The end of the output, for an error message.</param>
    public sealed record Result(int ExitCode, TimedRun Run, string Tail);

    public async Task<Result> RunAsync(ProcessStartInfo info)
    {
        var sources = new List<string>();
        var modes = new List<string>();
        var temperatures = new List<double>();

        ReadPower();
        var startCelsius = machine.ReadCelsius();

        var startedAt = time.GetTimestamp();
        using var process = Start(info, out var output);
        var end = WaitAsync(process);
        for (var tick = 1; await Task.WhenAny(end, Task.Delay(Interval, time)).ConfigureAwait(false) != end; tick++)
        {
            if (machine.ReadCelsius() is { } celsius)
                temperatures.Add(celsius);
            if (tick % TicksPerPowerReading == 0)
                ReadPower();
        }

        var seconds = time.GetElapsedTime(startedAt, await end.ConfigureAwait(false)).TotalSeconds;
        ReadPower();

        return new(process.ExitCode,
            new(seconds, startCelsius, temperatures.Count > 0 ? temperatures.Average() : null, temperatures.Count > 0 ? temperatures.Max() : null,
                temperatures.Count, sources, modes),
            process.ExitCode == 0 ? "" : await output.ReadAsync().ConfigureAwait(false));

        void ReadPower()
        {
            Note(sources, machine.ReadOnAc() switch { true => "mains", false => "battery", null => null });
            Note(modes, machine.ReadPowerMode());
        }

        static void Note(List<string> seen, string? value)
        {
            if (value is not null && seen.LastOrDefault() != value)
                seen.Add(value);
        }
    }

    // Takes the time at once, also while the caller is still reading a sensor.
    private async Task<long> WaitAsync(Process process)
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        return time.GetTimestamp();
    }

    private Process Start(ProcessStartInfo info, out OutputTail output)
    {
        info.UseShellExecute = false;
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        var process = start(info) ?? throw new Win32Exception("no process was started");
        process.StandardInput.Close();
        output = new(process.StandardOutput.BaseStream, process.StandardError.BaseStream);
        return process;
    }

    /// <summary>
    /// Empties the output, so that no terminal has to draw it, and keeps only its end. A build may leave a server behind that
    /// holds the output open, so nothing ever waits for the output to end.
    /// </summary>
    private sealed class OutputTail
    {
        private const int Limit = 2000;
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);

        private readonly List<byte> _tail = [];
        private readonly Task _done;

        public OutputTail(params Stream[] streams) => _done = Task.WhenAll(streams.Select(EmptyAsync));

        public async Task<string> ReadAsync()
        {
            await Task.WhenAny(_done, Task.Delay(Patience)).ConfigureAwait(false);
            lock (_tail)
                return Encoding.UTF8.GetString([.. _tail.TakeLast(Limit)]).Trim();
        }

        private async Task EmptyAsync(Stream stream)
        {
            var buffer = new byte[65536];
            try
            {
                while (await stream.ReadAsync(buffer).ConfigureAwait(false) is > 0 and var count)
                {
                    lock (_tail)
                    {
                        _tail.AddRange(buffer.AsSpan(Math.Max(0, count - Limit), Math.Min(count, Limit)));
                        if (_tail.Count > 2 * Limit)
                            _tail.RemoveRange(0, _tail.Count - Limit);
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
    }
}
