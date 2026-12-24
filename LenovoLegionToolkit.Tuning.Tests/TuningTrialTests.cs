using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LenovoLegionToolkit.Tuning.Tests;

public sealed class TuningTrialTests
{
    private const string Old = "old";
    private const string New = "new";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly FakeTimeProvider _time = new();
    private readonly TuningTrial _trial;

    private string _active = Old;
    private string _saved = Old;
    private int _asked;
    private int _kept;
    private int _undone;

    public TuningTrialTests() => _trial = new(TuningKind.CustomMode, Timeout, _time);

    private Task<TuningTrialResult> Run(Task<bool>? apply = null, bool canUndo = true) => _trial.RunAsync(
        async () =>
        {
            var applied = await (apply ?? Task.FromResult(true));
            if (applied)
                _active = New;
            return applied;
        },
        _ => _asked++,
        () =>
        {
            _kept++;
            _saved = _active;
            return Task.CompletedTask;
        },
        () =>
        {
            _undone++;
            if (canUndo)
                _active = _saved;
            return Task.FromResult(canUndo);
        });

    private static Task<TuningTrialResult> Finish(Task<TuningTrialResult> run) => run.WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task NoAnswerUndoes()
    {
        var run = Run();

        _time.Advance(Timeout - Second);
        Assert.False(_trial.Answered.IsCompleted);
        Assert.Equal(New, _active);

        _time.Advance(Second);
        Assert.Equal(TuningTrialResult.Undone, await Finish(run));
        Assert.Equal(Old, _active);
        Assert.Equal(Old, _saved);
        Assert.Equal(0, _kept);
    }

    [Fact]
    public async Task SavesOnlyAfterKeep()
    {
        var run = Run();
        _time.Advance(Timeout - Second);
        Assert.Equal(New, _active);
        Assert.Equal(Old, _saved);

        _trial.Keep();
        Assert.Equal(TuningTrialResult.Kept, await Finish(run));
        Assert.Equal(New, _saved);

        _time.Advance(Timeout);
        _trial.Undo();
        Assert.Equal(New, _active);
        Assert.Equal(0, _undone);
    }

    [Fact]
    public async Task UndoRestoresWithoutSaving()
    {
        var run = Run();
        _trial.Undo();
        _trial.Keep();

        Assert.Equal(TuningTrialResult.Undone, await Finish(run));
        Assert.Equal(Old, _active);
        Assert.Equal(Old, _saved);
        Assert.Equal((0, 1), (_kept, _undone));
    }

    [Fact]
    public async Task CountdownStartsWhenApplyHasFinished()
    {
        var apply = new TaskCompletionSource<bool>();
        var run = Run(apply.Task);

        _time.Advance(Timeout * 2);
        _trial.Keep();
        Assert.Equal(0, _asked);
        Assert.Equal(Timeout, _trial.Remaining);
        Assert.False(_trial.Answered.IsCompleted);

        apply.SetResult(true);
        await WaitUntilAsked();
        Assert.Equal(Timeout, _trial.Remaining);

        _time.Advance(Second);
        Assert.Equal(Timeout - Second, _trial.Remaining);

        _trial.Keep();
        Assert.Equal(TuningTrialResult.Kept, await Finish(run));
    }

    [Fact]
    public async Task UndoDuringApplyUndoesWithoutAsking()
    {
        var apply = new TaskCompletionSource<bool>();
        var run = Run(apply.Task);

        var end = _trial.UndoAndWaitAsync();
        Assert.False(end.IsCompleted);
        Assert.Equal(0, _undone);

        apply.SetResult(true);
        Assert.Equal(TuningTrialResult.Undone, await Finish(run));
        await end.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(Old, _active);
        Assert.Equal(0, _asked);
    }

    [Theory]
    [InlineData(false, true, TuningTrialResult.Undone)]
    [InlineData(false, false, TuningTrialResult.UndoFailed)]
    [InlineData(true, true, TuningTrialResult.Kept)]
    public async Task WaitingForTheEndReportsTheResult(bool keepFirst, bool canUndo, TuningTrialResult expected)
    {
        var run = Run(canUndo: canUndo);
        if (keepFirst)
            _trial.Keep();

        Assert.Equal(expected, await Finish(_trial.UndoAndWaitAsync()));
        Assert.Equal(expected, await Finish(run));
    }

    [Fact]
    public async Task UndoRunsAfterTheCallerReleasedItsLock()
    {
        // An apply of saved values ends the trial while it holds the lock that the undo needs.
        using var applyLock = new SemaphoreSlim(1, 1);
        var run = _trial.RunAsync(() => Task.FromResult(true), _ => { }, () => Task.CompletedTask, () =>
        {
            var entered = applyLock.Wait(TimeSpan.FromSeconds(5));
            if (entered)
                applyLock.Release();
            return Task.FromResult(entered);
        });

        // On the thread pool, because the test's own context would keep the undo from running inside this call.
        await Task.Run(() =>
        {
            applyLock.Wait();
            _trial.Undo();
            applyLock.Release();
        });

        Assert.Equal(TuningTrialResult.Undone, await Finish(run));
    }

    [Fact]
    public async Task KeepAfterTimeRanOutUndoes()
    {
        // The timer never fires, as after waking from sleep with a paused timer.
        var time = new StoppedTimerTimeProvider(_time);
        var trial = new TuningTrial(TuningKind.GpuOverclock, Timeout, time);
        var run = trial.RunAsync(() => Task.FromResult(true), _ => { }, () => throw new InvalidOperationException(), () => Task.FromResult(true));

        _time.Advance(Timeout);
        Assert.False(trial.Answered.IsCompleted);
        Assert.Equal(TimeSpan.Zero, trial.Remaining);

        trial.Keep();
        Assert.Equal(TuningTrialResult.Undone, await Finish(run));
    }

    [Fact]
    public async Task RefusedApplyNeitherAsksNorSaves()
    {
        Assert.Equal(TuningTrialResult.NotApplied, await Finish(Run(Task.FromResult(false))));
        Assert.Equal((0, 0, 0), (_asked, _kept, _undone));
    }

    [Fact]
    public async Task FailedApplyNeitherAsksNorSaves()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Finish(Run(Task.FromException<bool>(new InvalidOperationException()))));
        await _trial.UndoAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((0, 0, 0), (_asked, _kept, _undone));
    }

    [Fact]
    public async Task FailedUndoIsReported()
    {
        var run = Run(canUndo: false);
        _time.Advance(Timeout);

        Assert.Equal(TuningTrialResult.UndoFailed, await Finish(run));
        Assert.Equal(Old, _saved);
    }

    [Fact]
    public async Task RacingAnswersRunExactlyOneOutcome()
    {
        for (var i = 0; i < 500; i++)
        {
            var test = new TuningTrialTests();
            var run = test.Run();
            test._time.Advance(Timeout - Second);

            await Task.WhenAll(
                Task.Run(test._trial.Keep),
                Task.Run(test._trial.Undo),
                Task.Run(() => test._time.Advance(Second)));

            var result = await Finish(run);
            Assert.Equal(1, test._kept + test._undone);
            Assert.Equal(result == TuningTrialResult.Kept ? New : Old, test._saved);
            Assert.Equal(test._saved, test._active);
        }
    }

    private async Task WaitUntilAsked()
    {
        foreach (var _ in Enumerable.Range(0, 1000).TakeWhile(_ => _asked == 0))
            await Task.Delay(5);
        Assert.Equal(1, _asked);
    }

    private sealed class StoppedTimerTimeProvider(TimeProvider clock) : TimeProvider
    {
        public override long TimestampFrequency => clock.TimestampFrequency;
        public override long GetTimestamp() => clock.GetTimestamp();
        public override System.Threading.ITimer CreateTimer(System.Threading.TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new StoppedTimer();

        private sealed class StoppedTimer : System.Threading.ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
