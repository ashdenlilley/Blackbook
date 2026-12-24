using System;
using System.IO;
using System.Linq;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Linux;

/// <summary>
/// Decides whether saved tuning may be loaded. Two files on disk remember it:
/// the marker of <see cref="TuningCrashGuard"/> exists for the first minutes after loading, and the "active" file, with the
/// id of the boot, for as long as tuning is active. When the system goes to sleep or shuts down, both are removed. So an
/// "active" file from another boot means that the laptop froze or lost its power while it was tuned, also hours later.
/// The same id means that only the service ended.
/// </summary>
public sealed class SavedTuningGuard : IDisposable
{
    public const string Marker = "var/lib/blackbook/tuning-pending";
    public const string Active = "var/lib/blackbook/tuning-active";
    public const string Crashes = "run/blackbook/tuning-crashes";
    public const string SafeOption = "blackbook.safe=1";
    public const int MaxCrashes = 3;

    /// <summary>The same as in the Windows app.</summary>
    public static readonly TimeSpan HealthyPeriod = TimeSpan.FromMinutes(2);

    private readonly Sysfs _sysfs;
    private readonly string _boot;
    private readonly TuningCrashGuard _guard;
    private Exception? _failure;

    public SavedTuningGuard(Sysfs sysfs, TimeProvider? time)
    {
        _sysfs = sysfs;
        _boot = sysfs.Read("proc/sys/kernel/random/boot_id") ?? "unknown";
        SkipReason = sysfs.Read(TuningState.SkipFile);

        var active = sysfs.Read(Active);
        var marker = sysfs.Exists(Marker);
        if (active == _boot)
        {
            // Only the service ended. The values are still in the hardware, so this start is no second chance for them.
            var crashes = marker ? (sysfs.ReadNumber(Crashes) ?? 0) + 1 : 0;
            TryWrite(Crashes, $"{crashes}");
            if (crashes >= MaxCrashes)
                SkipReason ??= $"the service stopped {crashes} times while it loaded the values";
            RootFile.Delete(sysfs, Marker);
        }
        else if (active is not null || marker)
        {
            // Unlike the "active" file, the marker stays until this start proves healthy.
            if (!marker)
                TryWrite(Marker, "1");
            RootFile.Delete(sysfs, Active);
            SkipReason ??= "the laptop froze or lost its power while saved tuning was active";
        }

        if (sysfs.Read("proc/cmdline")?.Split(' ').Contains(SafeOption) == true)
            SkipReason ??= $"the laptop was started with {SafeOption}";
        if (SkipReason is not null)
            TryWrite(TuningState.SkipFile, SkipReason);

        _guard = new(sysfs.FullPath(Marker), HealthyPeriod, SkipReason is not null, time, e => _failure = e);
    }

    /// <summary>Why nothing is loaded since this boot, or null.</summary>
    public string? SkipReason { get; private set; }

    public bool IsSkipped(TuningKind kind) => _guard.IsSkipped(kind);

    /// <summary>Call right before writing to the hardware. Throws when a freeze would go unnoticed.</summary>
    public void Arm(TuningKind kind)
    {
        _failure = null;
        MarkActive();
        _guard.Arm(kind);
        if (_failure is { } failure)
            throw new CommandException($"The crash protection does not work ({failure.Message.TrimEnd('.')}), so nothing was loaded.");
    }

    /// <summary>Also right after a restart of the service, when nothing is written but the values are active.</summary>
    public void MarkActive()
    {
        if (_sysfs.Read(Active) == _boot)
            return;
        try
        {
            RootFile.Write(_sysfs, Active, _boot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CommandException($"The crash protection does not work ({e.Message.TrimEnd('.')}), so nothing was loaded.");
        }
    }

    /// <summary>Call when values of that kind did not become active.</summary>
    public void Clear(TuningKind kind, bool anyActive)
    {
        _guard.Clear(kind);
        if (!anyActive)
            RootFile.Delete(_sysfs, Active);
    }

    /// <summary>The user asked for the values, which ends the skip.</summary>
    public void EndSkip(TuningKind? kind = null)
    {
        foreach (var k in Enum.GetValues<TuningKind>().Where(k => kind is null || k == kind))
            _guard.EndSkip(k);
        if (Enum.GetValues<TuningKind>().Any(_guard.IsSkipped))
            return;
        SkipReason = null;
        RootFile.Delete(_sysfs, TuningState.SkipFile);
        RootFile.Delete(_sysfs, Crashes);
    }

    /// <summary>Call when the service is asked to stop, which also happens at a clean shutdown.</summary>
    public void CleanStop()
    {
        _guard.ClearAll();
        RootFile.Delete(_sysfs, Active);
    }

    public void Dispose() => _guard.Dispose();

    // A full disk must not keep the service from switching modes. Loading tuning then fails in Arm.
    private void TryWrite(string path, string text)
    {
        try
        {
            RootFile.Write(_sysfs, path, text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
