using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Messaging;
using LenovoLegionToolkit.Lib.Messaging.Messages;
using LenovoLegionToolkit.Lib.Resources;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Lib.Utils;

public class TuningGuard
{
    private static readonly TimeSpan HealthyPeriod = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan TrialTimeout = TimeSpan.FromSeconds(30);

    private readonly TuningCrashGuard _crashGuard = new(
        Path.Combine(Folders.AppData, "tuning_pending"),
        HealthyPeriod,
        AppFlags.Instance.SafeStart,
        onError: ex => Log.Instance.Trace($"Failed to update the tuning marker.", ex));

    private TuningTrial? _trial;

    /// <summary>Notifications need the main window, so the app repeats the latest one when startup is complete.</summary>
    public string? LastNotification { get; private set; }

    public TuningGuard()
    {
        if (_crashGuard.FoundMarker)
            LastNotification = Resource.Tuning_SkippedAfterCrash;
        else if (AppFlags.Instance.SafeStart)
            LastNotification = Resource.Tuning_SkippedSafeStart;

        Log.Instance.Trace($"Tuning guard started. [foundMarker={_crashGuard.FoundMarker}, safeStart={AppFlags.Instance.SafeStart}]");
    }

    public bool IsSkipped(TuningKind kind) => _crashGuard.IsSkipped(kind);

    public void Arm(TuningKind kind, bool isTrial = false)
    {
        if (!isTrial)
            EndReplacedTrial(kind);

        _crashGuard.Arm(kind, isTrial);
    }

    public void Clear(TuningKind kind, bool isTrial = false)
    {
        if (!isTrial)
            EndReplacedTrial(kind);

        _crashGuard.Clear(kind);
    }

    public void ClearAll() => _crashGuard.ClearAll();

    public async Task<TuningTrialResult> RunTrialAsync(TuningKind kind, Func<Task<bool>> apply, Action<TuningTrial> ask, Func<Task> keep, Func<Task<bool>> undo)
    {
        var trial = new TuningTrial(kind, TrialTimeout);
        if (Interlocked.CompareExchange(ref _trial, trial, null) is not null)
            throw new InvalidOperationException("Other new tuning is still waiting for an answer.");

        try
        {
            var result = await trial.RunAsync(apply, ask, keep, undo).ConfigureAwait(false);
            if (result == TuningTrialResult.Kept)
                _crashGuard.EndSkip(kind);

            Log.Instance.Trace($"Tuning trial finished. [kind={kind}, result={result}]");
            return result;
        }
        finally
        {
            Volatile.Write(ref _trial, null);
        }
    }

    /// <summary>Returns null when no trial is running.</summary>
    public async Task<TuningTrialResult?> EndTrialAsync() =>
        Volatile.Read(ref _trial) is { } trial ? await trial.UndoAndWaitAsync().ConfigureAwait(false) : null;

    // Saved values or another mode went to the hardware (Fn+Q, automation, resume), so the new values are no longer active.
    private void EndReplacedTrial(TuningKind kind)
    {
        if (Volatile.Read(ref _trial) is { } trial && trial.Kind == kind)
            trial.Undo();
    }

    public void Notify(string message)
    {
        LastNotification = message;
        MessagingCenter.Publish(new NotificationMessage(NotificationType.TuningWarning, message));
    }
}
