using System;
using System.IO;
using LenovoLegionToolkit.Lib.Messaging;
using LenovoLegionToolkit.Lib.Messaging.Messages;
using LenovoLegionToolkit.Lib.Resources;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Lib.Utils;

public class TuningGuard
{
    private static readonly TimeSpan HealthyPeriod = TimeSpan.FromMinutes(2);

    private readonly TuningCrashGuard _crashGuard = new(
        Path.Combine(Folders.AppData, "tuning_pending"),
        HealthyPeriod,
        AppFlags.Instance.SafeStart,
        onError: ex => Log.Instance.Trace($"Failed to update the tuning marker.", ex));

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

    public void Arm(TuningKind kind) => _crashGuard.Arm(kind);

    public void Clear(TuningKind kind) => _crashGuard.Clear(kind);

    public void ClearAll() => _crashGuard.ClearAll();

    public void Notify(string message)
    {
        LastNotification = message;
        MessagingCenter.Publish(new NotificationMessage(NotificationType.TuningWarning, message));
    }
}
