using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace LenovoLegionToolkit.Tuning;

public enum TuningKind
{
    CustomMode,
    GpuOverclock,
    CpuVoltage
}

/// <summary>
/// Remembers on disk that tuning was applied but not yet proven stable. A marker that survives into the next start
/// means the previous run died shortly after tuning, so automatic tuning is skipped for the run that finds it.
/// </summary>
public sealed class TuningCrashGuard : IDisposable
{
    private readonly object _lock = new();
    private readonly string _markerPath;
    private readonly TimeSpan _healthyPeriod;
    private readonly TimeProvider _timeProvider;
    private readonly Action<Exception>? _onError;

    private readonly HashSet<TuningKind> _pending = [];
    private readonly HashSet<TuningKind> _skipped = [];

    private bool _inheritedMarker;
    private ITimer? _timer;
    private int _timerId;

    public bool FoundMarker { get; }

    public TuningCrashGuard(string markerPath, TimeSpan healthyPeriod, bool skipAutomaticTuning = false, TimeProvider? timeProvider = null, Action<Exception>? onError = null)
    {
        _markerPath = markerPath;
        _healthyPeriod = healthyPeriod;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _onError = onError;

        FoundMarker = File.Exists(markerPath);

        if (FoundMarker || skipAutomaticTuning)
            _skipped.UnionWith(Enum.GetValues<TuningKind>());

        // The marker stays until this run proves healthy: if it dies early too, the next start is skipped as well.
        if (FoundMarker)
        {
            _inheritedMarker = true;
            RestartTimer();
        }
    }

    public bool IsSkipped(TuningKind kind)
    {
        lock (_lock)
            return _skipped.Contains(kind);
    }

    /// <summary>
    /// Call right before writing to the hardware. Automatic callers must check <see cref="IsSkipped"/> first: getting
    /// here means the user asked for this tuning, which ends the skip for that kind. A trial ends it only once kept.
    /// </summary>
    public void Arm(TuningKind kind, bool isTrial = false)
    {
        lock (_lock)
        {
            if (!isTrial)
                _skipped.Remove(kind);
            _pending.Add(kind);
            RestartTimer();

            try
            {
                if (Path.GetDirectoryName(_markerPath) is { Length: > 0 } directory)
                    Directory.CreateDirectory(directory);

                // Must reach the disk before the hardware write that may hang the machine.
                using var stream = new FileStream(_markerPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1, FileOptions.WriteThrough);
                stream.WriteByte((byte)'1');
                stream.Flush(true);
            }
            catch (Exception ex)
            {
                _onError?.Invoke(ex);
            }
        }
    }

    public void EndSkip(TuningKind kind)
    {
        lock (_lock)
            _skipped.Remove(kind);
    }

    /// <summary>Call when the tuning of that kind has been undone.</summary>
    public void Clear(TuningKind kind)
    {
        lock (_lock)
        {
            if (_pending.Remove(kind) && _pending.Count == 0 && !_inheritedMarker)
                DeleteMarker();
        }
    }

    /// <summary>Call on clean shutdown.</summary>
    public void ClearAll()
    {
        lock (_lock)
        {
            _pending.Clear();
            _inheritedMarker = false;
            DeleteMarker();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _timerId++;
            _timer?.Dispose();
        }
    }

    private void RestartTimer()
    {
        var id = ++_timerId;
        _timer?.Dispose();
        _timer = _timeProvider.CreateTimer(_ => OnHealthy(id), null, _healthyPeriod, Timeout.InfiniteTimeSpan);
    }

    private void OnHealthy(int timerId)
    {
        lock (_lock)
        {
            if (timerId == _timerId)
                ClearAll();
        }
    }

    private void DeleteMarker()
    {
        try
        {
            File.Delete(_markerPath);
        }
        catch (DirectoryNotFoundException) { /* Nothing was ever written */ }
        catch (Exception ex)
        {
            _onError?.Invoke(ex);
        }
    }
}
