using System;
using System.Threading;
using System.Threading.Tasks;

namespace LenovoLegionToolkit.Tuning;

public enum TuningTrialResult
{
    NotApplied,
    Kept,
    Undone,
    UndoFailed
}

/// <summary>
/// New tuning that is active but not saved. It is saved only when the user keeps it in time; anything else undoes it.
/// The first answer wins, so exactly one of keep and undo runs.
/// </summary>
public sealed class TuningTrial(TuningKind kind, TimeSpan timeout, TimeProvider? timeProvider = null)
{
    private readonly object _lock = new();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<TuningTrialResult> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private long? _startedAt;

    public TuningKind Kind { get; } = kind;

    public Task Answered => _answer.Task;

    public TimeSpan Remaining
    {
        get
        {
            lock (_lock)
            {
                var remaining = _startedAt is { } startedAt ? timeout - _timeProvider.GetElapsedTime(startedAt) : timeout;
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }
    }

    /// <summary>Has no effect before the countdown has started. After it has run out this is an undo.</summary>
    public void Keep()
    {
        lock (_lock)
        {
            // Timers can stand still while the machine sleeps, so the clock decides and not the timer.
            if (_startedAt is not null)
                _answer.TrySetResult(Remaining > TimeSpan.Zero);
        }
    }

    /// <summary>Can be called at any time. During the apply it takes effect as soon as the apply has finished.</summary>
    public void Undo() => _answer.TrySetResult(false);

    /// <summary>The result is <see cref="TuningTrialResult.Kept"/> when the user answered first.</summary>
    public Task<TuningTrialResult> UndoAndWaitAsync()
    {
        Undo();
        return _finished.Task;
    }

    /// <param name="apply">Must leave no new values behind when it returns false or throws.</param>
    /// <param name="ask">Called once the countdown has started. Must not block.</param>
    /// <param name="keep">Saves the new values.</param>
    /// <param name="undo">Restores the previous values, returns false when it could not.</param>
    public async Task<TuningTrialResult> RunAsync(Func<Task<bool>> apply, Action<TuningTrial> ask, Func<Task> keep, Func<Task<bool>> undo)
    {
        var result = TuningTrialResult.NotApplied;

        try
        {
            if (!await apply().ConfigureAwait(false))
                return result;

            lock (_lock)
                _startedAt = _timeProvider.GetTimestamp();

            await using var timer = _timeProvider.CreateTimer(_ => Undo(), null, timeout, Timeout.InfiniteTimeSpan);

            if (!_answer.Task.IsCompleted)
                ask(this);

            if (await _answer.Task.ConfigureAwait(false))
            {
                await keep().ConfigureAwait(false);
                return result = TuningTrialResult.Kept;
            }

            return result = await undo().ConfigureAwait(false) ? TuningTrialResult.Undone : TuningTrialResult.UndoFailed;
        }
        finally
        {
            _finished.TrySetResult(result);
        }
    }
}
