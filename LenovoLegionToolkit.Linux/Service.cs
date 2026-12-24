using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Linux;

/// <summary>
/// The background service: the automatic power modes and the saved tuning. It never waits itself. <see cref="Handle"/> gets
/// each event, and <see cref="Due"/> says when it has something to do without one.
/// </summary>
public sealed class Service : IDisposable
{
    /// <summary>Exists when the service has set, and may leave, the "custom" mode. One chosen by hand is left alone.</summary>
    public const string CustomFile = "run/blackbook/custom-by-service";

    /// <summary>Exists once the saved limits were dealt with after the boot.</summary>
    public const string BootFile = "run/blackbook/boot-done";

    /// <summary>After waking up, and after a program opened the GPU, the drivers need a moment.</summary>
    public static readonly TimeSpan Moment = TimeSpan.FromSeconds(2);

    /// <summary>The kernel announces the driver of the limits before its files are complete, so look once more.</summary>
    public static readonly TimeSpan LastLook = TimeSpan.FromSeconds(30);

    /// <summary>A program that asks for the GPU every second must not start a check every second.</summary>
    public static readonly TimeSpan GpuPause = TimeSpan.FromSeconds(30);

    /// <summary>How long after its start a power tool may set the mode that it saved.</summary>
    public static readonly TimeSpan ToolStart = TimeSpan.FromSeconds(15);

    private const string Warning = "<4>"; // systemd reads the priority of a line from this.

    private readonly Sysfs _sysfs;
    private readonly TextWriter _log;
    private readonly TimeProvider _time;
    private readonly Func<string, int> _gpu;
    private readonly SavedTuningGuard _guard;
    private readonly long _started;
    private readonly HashSet<string> _toolsSeen = [];

    private AutoSettings? _auto;
    private SavedTuning _tuning = SavedTuning.None;
    private string? _mode;
    private (bool? OnMains, bool Doubtful) _source;
    private bool _customBeforeSleep;
    private bool _gpuFailed;
    private string? _lastProblem;

    private TimeSpan? _sourceDue, _wakeDue, _bootDue, _gpuDue;
    private TimeSpan _gpuChecked = -GpuPause;

    /// <param name="gpu">Runs "check" or "load" for the GPU in a process of its own: one that has opened the GPU may keep it
    /// awake until it ends. "check" returns 0 when the saved values are active.</param>
    public Service(Sysfs sysfs, TextWriter log, Func<string, int> gpu, TimeProvider? time = null)
    {
        _sysfs = sysfs;
        _log = log;
        _gpu = gpu;
        _time = time ?? TimeProvider.System;
        _started = _time.GetTimestamp();
        _guard = new(sysfs, time);
    }

    private TimeSpan Now => _time.GetElapsedTime(_started);

    /// <summary>How long until <see cref="Handle"/> has to be called without an event, or null.</summary>
    public TimeSpan? Due => new[] { _sourceDue, _wakeDue, _bootDue, _gpuDue }.Min() is { } due ? due > Now ? due - Now : TimeSpan.Zero : null;

    public bool WantsGpu => Wants(TuningKind.GpuOverclock) && !_gpuFailed;

    public void Start()
    {
        _mode = PowerMode.Find(_sysfs)?.Current;
        if (_mode is not (null or PowerMode.Custom))
            LeftCustom();
        ReadSettings();
        if (_guard.SkipReason is { } reason && !_tuning.IsEmpty)
            Warn($"Saved tuning is not loaded: {reason}. Load it again with \"sudo blackbook tuning load\".");
        if (AnyLoaded)
            Attempt(_guard.MarkActive);

        // Nobody plugs a charger in while the service starts, so there is nothing to wait for.
        _source = AutoMode.ReadSource(_sysfs);
        if (_source.Doubtful)
            _sourceDue = Now + AutoMode.SettledWhenDoubtful;
        else
            FollowSource();
        FinishBoot();
        if (IsBootUnfinished)
            _bootDue = LastLook;

        LoadVoltage(isNew: false);
        if (Wants(TuningKind.GpuOverclock) && !IsLoaded(TuningKind.GpuOverclock))
            LoadGpu();
    }

    public void Handle(ServiceEvent events)
    {
        if (events.HasFlag(ServiceEvent.Settings))
            ChangeSettings();
        if (events.HasFlag(ServiceEvent.Load))
            LoadAgain();

        if (events.HasFlag(ServiceEvent.Wake) && _wakeDue is null)
        {
            _wakeDue = Now + Moment;
            _customBeforeSleep = _mode == PowerMode.Custom && IsLoaded(TuningKind.CustomMode);
        }

        // The hardware may forget the mode while it sleeps, which is nobody's choice.
        if (events.HasFlag(ServiceEvent.Mode) && _wakeDue is null)
            Attempt(FollowMode);
        if (events.HasFlag(ServiceEvent.Driver) && IsBootUnfinished)
            _bootDue = Now + Moment;
        if (events.HasFlag(ServiceEvent.Gpu) && WantsGpu)
            _gpuDue ??= Max(Now + Moment, _gpuChecked + GpuPause);

        if ((events & (ServiceEvent.Power | ServiceEvent.Wake | ServiceEvent.Driver)) != 0 || _sourceDue <= Now)
            WatchSource();
        if (_wakeDue <= Now)
        {
            _wakeDue = null;
            WakeUp();
        }
        if (_bootDue <= Now)
        {
            _bootDue = null;
            _mode ??= PowerMode.Find(_sysfs)?.Current;
            if (_sourceDue is null)
                FollowSource();
            FinishBoot();
            if (IsBootUnfinished && Now < LastLook)
                _bootDue = LastLook;
        }
        if (_gpuDue <= Now)
        {
            _gpuDue = null;
            CheckGpu();
        }
    }

    /// <summary>The hardware stays as it is.</summary>
    public void Stop() => _guard.CleanStop();

    public void Dispose() => _guard.Dispose();

    // --- Settings ---

    private void ReadSettings()
    {
        _auto = null;
        if (_sysfs.Exists(AutoMode.ConfigFile))
        {
            _auto = AutoMode.ReadSettings(_sysfs);
            if (_auto is null)
                Warn($"/{AutoMode.ConfigFile} cannot be read or holds unknown settings, so the power mode is left alone.");
        }

        var tuning = SavedTuning.Read(_sysfs);
        if (tuning is null)
            Warn($"/{SavedTuning.File} is not what Blackbook wrote, so no saved tuning is used.");
        _tuning = tuning ?? SavedTuning.None;
    }

    private void ChangeSettings()
    {
        var before = _tuning;
        ReadSettings();
        foreach (var (kind, name, _) in SavedTuning.Kinds)
        {
            var saved = _tuning.Describe(kind);
            if (saved == before.Describe(kind))
                continue;
            RootFile.Delete(_sysfs, TuningState.StateFile(kind));
            if (saved is null)
            {
                Say($"Forgot the saved {name}; what is active stays.");
                _guard.Clear(kind, AnyLoaded);
                continue;
            }

            // Saving means that the values are active now and that the user wants them.
            _guard.EndSkip(kind);
            switch (kind)
            {
                case TuningKind.CustomMode when _mode == PowerMode.Custom:
                    Attempt(() => EnterCustom(own: _auto is null));
                    MarkDone(BootFile);
                    break;
                case TuningKind.CpuVoltage:
                    LoadVoltage(isNew: true);
                    break;
                case TuningKind.GpuOverclock:
                    _gpuFailed = false;
                    LoadGpu();
                    break;
            }
        }

        if (_sourceDue is null)
            FollowSource();
    }

    /// <summary>"blackbook tuning load": as at boot, whatever was skipped or changed by hand.</summary>
    private void LoadAgain()
    {
        Say("Loading the saved tuning again, as asked.");
        _guard.EndSkip();
        foreach (var (kind, _, _) in SavedTuning.Kinds)
        {
            RootFile.Delete(_sysfs, TuningState.StateFile(kind));
            RootFile.Delete(_sysfs, TuningState.ByHandFile(kind));
        }
        RootFile.Delete(_sysfs, BootFile);
        if (_auto is not null)
            RootFile.Delete(_sysfs, AutoMode.SourceFile);

        _gpuFailed = false;
        FollowSource();
        FinishBoot();
        LoadVoltage(isNew: true);
        if (Wants(TuningKind.GpuOverclock))
            LoadGpu();
        // Last, because the command waits for it.
        RootFile.Delete(_sysfs, TuningState.LoadRequest);
    }

    // --- Power source and mode ---

    /// <summary>A new source has to stay the same for a moment, or a loose plug would switch the mode back and forth.</summary>
    private void WatchSource()
    {
        var source = AutoMode.ReadSource(_sysfs);
        if (_auto is null || (source is { OnMains: { } known, Doubtful: false } && AutoMode.HandledSource(_sysfs) == AutoMode.Name(known)))
            _sourceDue = null; // Most events only report a new battery percentage.
        else if (source != _source || _sourceDue is null)
            _sourceDue = Now + (source.Doubtful ? AutoMode.SettledWhenDoubtful : AutoMode.Settled);
        else if (_sourceDue <= Now)
        {
            _sourceDue = null;
            FollowSource();
        }

        _source = source;
    }

    private void FollowSource()
    {
        if (_auto is null)
            return;
        var handled = AutoMode.HandledSource(_sysfs);
        // Shortly after the boot the drivers may still be on their way.
        if (handled is null && Now < LastLook && (PowerMode.Find(_sysfs) is null || (_tuning.Limits is not null && PowerLimit.FindAll(_sysfs).Count == 0)))
            return;

        Attempt(() =>
        {
            if (AutoMode.ReadSource(_sysfs).OnMains is not { } onMains)
                throw new CommandException("The power source is unknown, so the power mode was left alone.");
            if (handled == AutoMode.Name(onMains))
                return;
            var name = _auto.For(onMains);
            // The choice by hand was for the other source.
            if (name == PowerMode.Custom)
                RootFile.Delete(_sysfs, TuningState.ByHandFile(TuningKind.CustomMode));
            Say($"On {AutoMode.Name(onMains)}: {SetMode(name)}");
            RootFile.Write(_sysfs, AutoMode.SourceFile, AutoMode.Name(onMains));
            MarkDone(BootFile);
        });
    }

    /// <summary>Returns what happened.</summary>
    private string SetMode(string name)
    {
        var mode = PowerMode.Find(_sysfs) ?? throw new CommandException($"The power mode is {PowerMode.Unavailable}.");
        if (name == PowerMode.Custom)
        {
            if (_tuning.Limits is null)
                throw new CommandException("The \"custom\" mode is not set, because no limits are saved.");
            if (_guard.IsSkipped(TuningKind.CustomMode))
                return $"{SetNamedMode(mode, PowerMode.Balanced)} It replaces custom, because the saved limits are skipped.";
            EnterCustom(own: true);
            return "the power mode is custom with the saved limits.";
        }

        // The firmware would drop limits that the user has set. Right after a boot nobody has: with saved limits, the firmware
        // then only kept the mode that this service had set before.
        if (mode.Current == PowerMode.Custom && !_sysfs.Exists(CustomFile) && (_tuning.Limits is null || _sysfs.Exists(BootFile)))
            return "the power mode is \"custom\" and stays, because the firmware would drop its limits.";
        return SetNamedMode(mode, name);
    }

    private string SetNamedMode(PowerMode mode, string name)
    {
        var change = mode.Set(name);
        if (change.Previous != name)
            Changes.Apply(_sysfs, [change]);
        _mode = name;
        LeftCustom();
        return change.Previous == name ? $"the power mode already is {name}." : $"set {change}.";
    }

    /// <summary>Limits only work in the custom mode, and the mode is only useful with them, so both are set or none.</summary>
    /// <param name="own">Whether an automatic mode may leave it again.</param>
    private void EnterCustom(bool own)
    {
        const TuningKind kind = TuningKind.CustomMode;
        var mode = PowerMode.Find(_sysfs) ?? throw new CommandException($"The power mode is {PowerMode.Unavailable}.");
        var enter = mode.Set(PowerMode.Custom);
        var limits = SavedLimits.Check(_sysfs, _tuning.Limits!);
        if (limits.Usable.Count == 0)
            throw Failed($"none of the saved limits can be used ({string.Join("; ", limits.Refusals)}), so the power mode stays {enter.Previous}");

        try
        {
            _guard.Arm(kind);
            if (enter.Previous != PowerMode.Custom)
                Changes.Apply(_sysfs, [enter]);
            // Outside the custom mode the driver shows the limits of the active mode, so look again.
            limits = SavedLimits.Check(_sysfs, _tuning.Limits!);
            if (limits.Usable.Count == 0)
                throw new CommandException($"None of the saved limits can be used ({string.Join("; ", limits.Refusals)}).");
            Changes.Apply(_sysfs, limits.Changes(_sysfs));
        }
        catch (CommandException e)
        {
            var back = "";
            if (enter.Previous != PowerMode.Custom && mode.Current == PowerMode.Custom && mode.Choices.Contains(enter.Previous))
            {
                Changes.Apply(_sysfs, [mode.Set(enter.Previous)]);
                back = $" The power mode is {enter.Previous} again.";
            }
            _mode = mode.Current;
            throw Failed(e.Message + back);
        }

        _mode = PowerMode.Custom;
        if (own)
            MarkDone(CustomFile);
        foreach (var refusal in limits.Refusals)
            Warn($"Saved limit skipped: {refusal}.");
        SetState(kind, TuningState.Loaded, limits.Refusals.Count == 0 ? null : $"without {string.Join("; ", limits.Refusals)}");

        CommandException Failed(string reason)
        {
            if (_mode != PowerMode.Custom)
                RootFile.Delete(_sysfs, CustomFile);
            SetState(kind, "not loaded", reason);
            _guard.Clear(kind, AnyLoaded);
            return new($"The saved limits were not loaded: {reason.TrimEnd('.')}.");
        }
    }

    private void FollowMode()
    {
        var mode = PowerMode.Find(_sysfs);
        var current = mode?.Current;
        if (current is null || current == _mode)
            return;

        var before = _mode;
        _mode = current;
        // power-profiles-daemon sets the mode that it saved when it starts, which is always after this service.
        if (before is not null && NewPowerTool() is { } tool && (_auto is not null || _sysfs.Exists(CustomFile)))
        {
            if (before != PowerMode.Custom)
                Say($"{tool} set {current} when it started; {SetNamedMode(mode!, before)}");
            else if (_sysfs.Exists(CustomFile))
            {
                EnterCustom(own: true);
                Say($"{tool} set {current} when it started; the power mode is custom with the saved limits again.");
            }
            else
                LeftCustom(tool);
            return;
        }

        if (current != PowerMode.Custom)
            LeftCustom();
    }

    private void LeftCustom(string? tool = null)
    {
        _customBeforeSleep = false;
        RootFile.Delete(_sysfs, CustomFile);
        if (!IsLoaded(TuningKind.CustomMode))
            return;
        SetState(TuningKind.CustomMode, "not active", $"{tool ?? "the power mode"} changed to {_mode ?? "unknown"}");
        _guard.Clear(TuningKind.CustomMode, AnyLoaded);
    }

    /// <summary>Returns a power tool that started just now, once for each start.</summary>
    private string? NewPowerTool()
    {
        if (!double.TryParse(_sysfs.Read("proc/uptime")?.Split(' ')[0], out var uptime))
            return null;
        foreach (var process in _sysfs.Directories("proc").Where(d => char.IsAsciiDigit(d["proc/".Length])))
        {
            if (Doctor.PowerTool(_sysfs, process) is not { } tool)
                continue;
            // The name before the last parenthesis may contain anything. Field 22 is the start, in hundredths of a second.
            var fields = _sysfs.Read($"{process}/stat")?.Split(')')[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields?.Length > 19 && long.TryParse(fields[19], out var start) && uptime - start / 100.0 < ToolStart.TotalSeconds && _toolsSeen.Add($"{process} {start}"))
                return tool;
        }

        return null;
    }

    // --- Boot and sleep ---

    private bool IsBootUnfinished => (_auto is not null && AutoMode.HandledSource(_sysfs) is null) || (_auto is null && _tuning.Limits is not null && !_sysfs.Exists(BootFile));

    /// <summary>Without automatic modes, saved limits are loaded once after each boot, together with the custom mode.</summary>
    private void FinishBoot()
    {
        if (_auto is not null || _tuning.Limits is null || _sysfs.Exists(BootFile) || PowerMode.Find(_sysfs) is not { } mode)
            return;
        // The driver of the limits may be the later one of the two.
        if (PowerLimit.FindAll(_sysfs).Count == 0 && Now < LastLook)
            return;

        MarkDone(BootFile);
        Attempt(() =>
        {
            if (!_guard.IsSkipped(TuningKind.CustomMode))
            {
                EnterCustom(own: true);
                Say("The power mode is custom with the saved limits.");
            }
            else if (mode.Current == PowerMode.Custom)
                // The firmware may have kept the mode and the limits over the restart.
                Say($"The saved limits are skipped: {SetNamedMode(mode, PowerMode.Balanced)}");
        });
    }

    private void WakeUp()
    {
        if (_customBeforeSleep && Wants(TuningKind.CustomMode))
        {
            Attempt(() =>
            {
                var limits = SavedLimits.Check(_sysfs, _tuning.Limits!);
                var forgotten = _mode != PowerMode.Find(_sysfs)?.Current || limits.Changes(_sysfs).Count > 0;
                EnterCustom(own: _sysfs.Exists(CustomFile));
                if (forgotten)
                    Say("The saved limits were set again after waking up.");
            });
        }
        else
            Attempt(FollowMode);

        LoadVoltage(isNew: true);
        _gpuFailed = false;
        if (Wants(TuningKind.GpuOverclock))
            LoadGpu();
    }

    // --- CPU voltage and GPU ---

    private void LoadVoltage(bool isNew)
    {
        const TuningKind kind = TuningKind.CpuVoltage;
        if (!Wants(kind) || (!isNew && _sysfs.Exists(TuningState.StateFile(kind))))
            return;

        Attempt(() =>
        {
            try
            {
                // Sleep removed the note that tuning is active, also when the CPU kept its offset.
                if (CpuVoltage.Load(_tuning.CpuVoltage!.Value, _sysfs, () => _guard.Arm(kind)))
                    Say($"CPU voltage: {_tuning.Describe(kind)}");
                else
                    _guard.MarkActive();
                SetState(kind, TuningState.Loaded);
            }
            catch (CommandException e)
            {
                SetState(kind, "not loaded", e.Message);
                _guard.Clear(kind, AnyLoaded);
                throw new CommandException($"The saved CPU voltage was not loaded: {e.Message}");
            }
        });
    }

    /// <summary>A program opened the GPU. The driver may have forgotten the values since they were loaded.</summary>
    private void CheckGpu()
    {
        if (!WantsGpu || !IsGpuAwake())
            return;
        _gpuChecked = Now;
        if (_gpu("check") != 0)
            LoadGpu();
        else if (!IsLoaded(TuningKind.GpuOverclock))
        {
            Attempt(_guard.MarkActive);
            SetState(TuningKind.GpuOverclock, TuningState.Loaded);
        }
    }

    /// <summary>Only while the GPU is awake: waking it only for this would cost battery, and it would forget the values again.</summary>
    private void LoadGpu()
    {
        const TuningKind kind = TuningKind.GpuOverclock;
        if (!IsGpuAwake())
        {
            SetState(kind, "waiting", "until a program uses the GPU");
            return;
        }

        Attempt(() =>
        {
            _guard.Arm(kind);
            _gpuChecked = Now;
            if (_gpu("load") == 0)
            {
                SetState(kind, TuningState.Loaded);
                return;
            }

            _gpuFailed = true;
            SetState(kind, "not loaded", "the driver or a check refused it; the log says why");
            _guard.Clear(kind, AnyLoaded);
        });
    }

    // Without its file the driver is not ready, and asking it would load it.
    private bool IsGpuAwake() => _sysfs.Exists("dev/nvidia0") && Gpu.IsAwake(_sysfs);

    // --- Helpers ---

    private bool Wants(TuningKind kind) => _tuning.Describe(kind) is not null && !_guard.IsSkipped(kind) && !TuningState.IsByHand(_sysfs, kind);

    private bool IsLoaded(TuningKind kind) => _sysfs.Read(TuningState.StateFile(kind))?.StartsWith(TuningState.Loaded) == true;

    private bool AnyLoaded => SavedTuning.Kinds.Any(k => IsLoaded(k.Kind));

    private void SetState(TuningKind kind, string state, string? detail = null)
    {
        var text = detail is null ? state : $"{state}: {detail}";
        if (_sysfs.Read(TuningState.StateFile(kind)) != text)
            Attempt(() => RootFile.Write(_sysfs, TuningState.StateFile(kind), text));
    }

    private void MarkDone(string file)
    {
        if (!_sysfs.Exists(file))
            RootFile.Write(_sysfs, file, "");
    }

    /// <summary>A failure is logged, and the next event tries again. The same one is logged only once.</summary>
    private void Attempt(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) when (e is CommandException or IOException or UnauthorizedAccessException)
        {
            if (e.Message != _lastProblem)
                Warn(e.Message);
            _lastProblem = e.Message;
        }
    }

    private void Say(string text)
    {
        _lastProblem = null;
        _log.WriteLine(text);
    }

    private void Warn(string text) => _log.WriteLine(string.Join(Environment.NewLine, text.Split(Environment.NewLine).Select(l => Warning + l)));

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
