using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace LenovoLegionToolkit.Tuning;

/// <summary>
/// Samples the battery at a fixed interval. Every sample stands for the time since the previous one, as measured by the
/// clock; time without a usable sample is counted as missing and never filled in.
/// </summary>
public sealed class BatteryMeasurement(Func<BatteryReading> read, TimeProvider time)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan LongestInterval = 1.5 * Interval;
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(2);

    // Below this many of the smallest steps seen, the capacity is too coarse to check a 10% difference. Every gap adds
    // another start and end that can be off by a step.
    private const int MinCapacitySteps = 10;

    private readonly List<(double Watts, double Seconds)> _samples = [];
    private int _missing;
    private int _gaps;

    private long _capacityAt;
    private double? _capacity;
    private double _capacityDrop;
    private double _capacitySeconds;
    private double _capacityStep = double.MaxValue;

    public bool StoppedByAc { get; private set; }

    /// <summary>Returns null when AC was connected, which makes the run invalid, or when there was no usable sample.</summary>
    /// <param name="first">Marks the start; it is not a sample itself.</param>
    /// <param name="stop">Ends the run early.</param>
    public async Task<BatteryRun?> RunAsync(BatteryReading first, string label, int minutes, CancellationToken stop)
    {
        var startedAt = time.GetLocalNow();
        var last = first;
        var tick = time.GetTimestamp();
        var clock = time.GetUtcNow();
        var partial = false;
        RestartCapacity(first, tick);

        for (var left = (long)(TimeSpan.FromMinutes((long)minutes) / Interval); left > 0; left--)
        {
            try
            {
                await Task.Delay(Interval, time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                partial = true;
                break;
            }

            var reading = read();
            if (reading.OnAc == true)
            {
                StoppedByAc = true;
                return null;
            }

            var (previousTick, previousClock) = (tick, clock);
            (tick, clock) = (time.GetTimestamp(), time.GetUtcNow());
            var elapsed = time.GetElapsedTime(previousTick, tick);

            // The timestamp stands still during sleep on Linux and may run on Windows, so the wall clock is needed as well.
            if (elapsed > LongestInterval || clock - previousClock - elapsed > ClockTolerance)
            {
                _gaps++;
                _missing++;
                RestartCapacity(reading, tick);
            }
            else
            {
                AddCapacity(reading, tick);
                // A running laptop on battery cannot draw nothing: zero means that the firmware has no value yet.
                if (reading is { OnAc: false, DischargeWatts: > 0 and var watts })
                    _samples.Add((watts, elapsed.TotalSeconds));
                else
                    _missing++;
            }

            last = reading;
        }

        if (_samples.Count == 0)
            return null;

        var seconds = _samples.Sum(s => s.Seconds);
        var joules = _samples.Sum(s => s.Watts * s.Seconds);
        var average = joules / seconds;
        var fullWh = first.FullWh ?? last.FullWh;

        return new(label,
            RuntimeInformation.OSDescription,
            startedAt,
            partial,
            seconds / 60,
            _samples.Count,
            _missing,
            _gaps,
            average,
            Math.Sqrt(_samples.Sum(s => s.Seconds * Math.Pow(s.Watts - average, 2)) / seconds),
            _samples.Min(s => s.Watts),
            _samples.Max(s => s.Watts),
            joules / 3600,
            fullWh,
            first.RemainingWh / fullWh * 100,
            last.RemainingWh / fullWh * 100,
            _capacityDrop >= MinCapacitySteps * (_gaps + 1) * _capacityStep ? _capacityDrop * 3600 / _capacitySeconds : null);
    }

    private void RestartCapacity(BatteryReading reading, long tick) => (_capacity, _capacityAt) = (reading.RemainingWh, tick);

    private void AddCapacity(BatteryReading reading, long tick)
    {
        if (reading.RemainingWh is not { } capacity)
            return;

        if (_capacity is { } previous)
        {
            var drop = previous - capacity;
            _capacityDrop += drop;
            _capacitySeconds += time.GetElapsedTime(_capacityAt, tick).TotalSeconds;
            if (drop != 0)
                _capacityStep = Math.Min(_capacityStep, Math.Abs(drop));
        }

        RestartCapacity(reading, tick);
    }
}
