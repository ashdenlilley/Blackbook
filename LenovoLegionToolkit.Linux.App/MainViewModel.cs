using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace LenovoLegionToolkit.Linux.App;

public enum Page
{
    Overview,
    Power,
    Gpu,
    Voltage,
    Fans,
    Startup,
    Setup
}

public sealed record FanLine(string Name, string Speed);

/// <summary>Everything the window shows. All members are used from the UI thread; reading and commands run elsewhere.</summary>
public sealed class MainViewModel : Observable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    private readonly Backend _backend;
    private readonly DispatcherTimer _poll;
    private readonly DispatcherTimer _countdown;
    private readonly SemaphoreSlim _reading = new(1);
    private readonly SemaphoreSlim _readingGpu = new(1);
    private readonly List<Command> _commands = [];

    private Status? _status;
    private GpuReading? _gpu;
    private GpuUsers? _gpuUsers;
    private string _gpuUsersState = "Checking…";
    private VoltageReading? _voltage;
    private bool _voltageChanged;
    private CommandRun? _run;
    private long _appliedAt;

    private string _gpuReadAt = "Not read yet";
    private IReadOnlyList<Check> _checks = [];
    private string _checksSummary = "Checking…";
    private string _activityTitle = "";
    private string _activityState = "";
    private string _activityOutput = "";
    private bool _activityFailed;
    private bool _isAsking;
    private Page _selectedPage;
    private bool _isReadingGpu;

    public MainViewModel(Backend backend)
    {
        _backend = backend;
        ChangesUnavailable = backend.ChangesUnavailable;

        ConservationChoices =
        [
            new("on", "On", Change("Conservation on", () => ["conservation", "on"])),
            new("off", "Off", Change("Conservation off", () => ["conservation", "off"]))
        ];

        ApplyLimits = Change("Power limits", () => ["limits", .. Limits.Where(l => l.IsEdited).Select(l => l.Argument)], () => LimitsEnabled && Limits.Any(l => l.IsEdited));
        DiscardLimits = Local(() => Each(Limits, l => l.Discard()), () => Limits.Any(l => l.IsEdited));
        UseDefaultLimits = Local(() => Each(Limits, l => l.Wanted = l.Default ?? l.Wanted), () => LimitsEnabled && Limits.Any(l => l.Default is not null && l.Default != l.Wanted));
        Reset = Change("Reset power", () => ["reset"], () => _status?.PowerMode is not null);

        TurnOnAuto = Change("Automatic modes", () => Auto.Arguments, () => Auto.CanTurnOn);
        TurnOffAuto = Change("Turn off automatic modes", () => ["auto", "off"], () => Auto.IsOn);
        Auto.Edited += Refresh;

        Service = new()
        {
            Items = SavedTuning.Kinds.Select(k => new SavedItem(k.Name,
                Change($"Save {k.Label} for each start", () => ["tuning", "save", k.Name]),
                Change($"Forget the saved {k.Label}", () => ["tuning", "off", k.Name], () => Service!.Items.Single(i => i.Name == k.Name).IsSaved))).ToArray()
        };
        LoadTuning = Change("Load the saved tuning", () => ["tuning", "load"], () => Service.CanLoad);
        Vrr = new(backend.ReadVrr, (title, args, when) => Change(title, args, when, asUser: true), action => Local(action));

        ReadGpu = Local(() => _ = ReadGpuAsync(), () => !IsReadingGpu && ChangesUnavailable is null);
        ReadGpuUsers = Local(() => _ = ReadGpuUsersAsync());
        ApplyGpu = Change("GPU tuning", () => ["gpu", .. GpuSettings.Where(s => s.IsEdited).Select(s => s.Argument)], () => GpuSettings.Any(s => s.IsEdited), isTrial: true);
        DiscardGpu = Local(() => Each(GpuSettings, s => s.Discard()), () => GpuSettings.Any(s => s.IsEdited));
        RemoveMaxClock = Change("Remove the maximum GPU clock", () => ["gpu", "max-clock=off"], isTrial: true);
        ResetGpu = Change("Reset GPU tuning", () => ["gpu", "reset"]);

        ReadVoltage = Change("Read the CPU voltage offset", () => ["cpu-voltage", "--json"]);
        ApplyVoltage = Change("CPU voltage offset", () => ["cpu-voltage", Voltage.Wanted!.Value.ToString("0", CultureInfo.InvariantCulture)], () => Voltage is { IsEdited: true, Wanted: < 0 }, isTrial: true);
        ResetVoltage = Change("Reset the CPU voltage", () => ["cpu-voltage", "reset"]);

        Keep = Local(() => Answer(true), () => IsAsking);
        Undo = Local(() => Answer(false), () => IsAsking);
        HideActivity = Local(() =>
        {
            ActivityTitle = "";
            Changed(nameof(HasActivity));
        }, () => !IsBusy);
        RunDoctor = Local(() => _ = ReadChecksAsync());

        Voltage.Update(NoVoltage);
        Voltage.Edited += Refresh;

        _poll = new(PollInterval, DispatcherPriority.Background, (_, _) => _ = PollAsync());
        _poll.Stop();
        _countdown = new(TimeSpan.FromMilliseconds(200), DispatcherPriority.Normal, (_, _) => Changed(nameof(SecondsLeft), nameof(Countdown)));
        _countdown.Stop();
    }

    // Only a lower voltage is offered; the command line tool refuses anything else as well.
    private static Reading NoVoltage => new(null, null, 0);

    public string? ChangesUnavailable { get; }
    public bool CanChange => ChangesUnavailable is null && !IsBusy;

    public Page SelectedPage
    {
        get => _selectedPage;
        set
        {
            if (!Set(ref _selectedPage, value))
                return;
            Changed(nameof(PageIndex));
            if (value is Page.Power or Page.Startup)
                _ = ReadStatusAsync();
            if (value == Page.Power)
                _ = Vrr.ReadAsync();

            if (value == Page.Gpu)
                _ = OpenGpuPageAsync();
            if (value == Page.Setup)
                _ = ReadChecksAsync();
        }
    }

    public int PageIndex
    {
        get => (int)SelectedPage;
        set => SelectedPage = (Page)Math.Max(value, 0);
    }

    // --- Overview ---

    public bool HasStatus => _status is not null;
    public string Machine => _status is { } s ? s.Model ?? s.ProductName ?? "Model not reported" : "Reading…";
    public string? System => _status is { } s ? string.Join("  ·  ", new[] { s.Kernel is null ? null : $"Linux {s.Kernel}", s.BiosVersion is null ? null : $"BIOS {s.BiosVersion}" }.OfType<string>()) : null;

    public bool HasBattery => _status?.Battery is not null;
    public string? BatteryReason => Why("battery");
    public string BatteryPercent => _status?.Battery?.Percent is { } p ? $"{p}%" : "Not reported";
    public bool HasPercent => _status?.Battery?.Percent is not null;
    public double BatteryLevel => _status?.Battery?.Percent ?? 0;
    public string BatteryState => _status?.Battery?.State ?? "State not reported";
    public string BatteryWatts => _status?.Battery?.Watts is { } w ? string.Create(CultureInfo.InvariantCulture, $"{Math.Abs(w):0.0} W") : "Not reported";

    public string WattsCaption => _status?.Battery?.State switch
    {
        "Charging" => "Going into the battery",
        "Discharging" => "Drawn from the battery",
        _ => "Battery power"
    };

    public string Ac => _status?.AcOnline switch { true => "Connected", false => "Not connected", null => "Not reported" };

    public IReadOnlyList<Choice> ConservationChoices { get; }
    public bool HasConservation => _status is not null && ConservationReason is null;
    public string? ConservationReason => Why("charging") ?? (_status is { Conservation: null } ? "The current setting cannot be read." : null);
    public string? ChargeType => _status?.ChargeType is { } t ? $"Charge type {t.Replace('_', ' ')}" : null;

    // --- Power mode and limits ---

    public ObservableCollection<Choice> Modes { get; } = [];
    public string? ModeReason => Why("powerMode") ?? (_status is { PowerMode: null } ? "The current power mode cannot be read." : null);
    public string ModeText => _status?.PowerMode is { } m ? Label(m) : _status is null ? "Reading…" : "Not available";

    public ObservableCollection<Setting> Limits { get; } = [];
    public bool HasLimits => Limits.Count > 0;
    public string? LimitsReason => Why("powerLimits");
    public bool LimitsEnabled => CanChange && _status?.PowerMode == PowerMode.Custom;
    public string? LimitsHint => !HasLimits || _status?.PowerMode == PowerMode.Custom ? null
        : "Limits can only be changed in the Custom mode. These are the limits of the active mode.";

    public Command ApplyLimits { get; }
    public Command DiscardLimits { get; }
    public Command UseDefaultLimits { get; }
    public Command Reset { get; }

    public AutoSection Auto { get; } = new();
    public Command TurnOnAuto { get; }
    public Command TurnOffAuto { get; }

    public ServiceSection Service { get; }
    public Command LoadTuning { get; }
    public VrrSection Vrr { get; }

    // --- GPU ---

    public ObservableCollection<Setting> GpuSettings { get; } = [];
    public bool HasGpuSettings => GpuSettings.Count > 0;
    public bool HasMaxClock => GpuSettings.Any(s => s.Name == "max-clock");
    public string? GpuReason => ChangesUnavailable is not null ? "Blackbook has to be installed to read the GPU." : _gpu?.Reason;
    public string GpuName => _gpu?.Name ?? "NVIDIA GPU";
    public string? GpuState => _gpu?.State;
    public string GpuReadAt { get => _gpuReadAt; private set => Set(ref _gpuReadAt, value); }

    public bool IsReadingGpu
    {
        get => _isReadingGpu;
        private set
        {
            if (Set(ref _isReadingGpu, value))
                Refresh();
        }
    }

    public IReadOnlyList<GpuUser> GpuUserList => _gpuUsers?.Users ?? [];
    public string GpuUsersState { get => _gpuUsersState; private set => Set(ref _gpuUsersState, value); }
    public string? GpuUsersNote => _gpuUsers?.Incomplete;

    public Command ReadGpu { get; }
    public Command ReadGpuUsers { get; }
    public Command ApplyGpu { get; }
    public Command DiscardGpu { get; }
    public Command RemoveMaxClock { get; }
    public Command ResetGpu { get; }

    // --- CPU voltage ---

    public Setting Voltage { get; } = new("cpu-voltage", "Voltage offset", "mV");
    public string VoltageState => _voltageChanged ? "Changed since it was last read. Read it again to see the active value."
        : _voltage is null ? "Not read yet. Reading it needs your password."
        : _voltage.Offset is null ? _voltage.Reason!
        : Voltage.State;

    /// <summary>While a trial runs the value is active, although it cannot be read without the password.</summary>
    public bool VoltageNotApplied => Voltage.IsEdited && !IsAsking;

    public Command ReadVoltage { get; }
    public Command ApplyVoltage { get; }
    public Command ResetVoltage { get; }

    // --- Fans ---

    public IReadOnlyList<FanLine> Fans => _status?.Fans.Select(f => new FanLine(f.Name,
        (f.Rpm switch { null => "Not reported", 0 => "Off", { } rpm => $"{rpm} RPM" })
        + (f.Target switch { null => "", 0 => "  ·  automatic", { } target => $"  ·  set to {target} RPM" }))).ToArray() ?? [];
    public string? FansReason => Why("fans");

    // --- Setup ---

    public IReadOnlyList<Check> Checks { get => _checks; private set => Set(ref _checks, value); }
    public string ChecksSummary { get => _checksSummary; private set => Set(ref _checksSummary, value); }
    public Command RunDoctor { get; }

    // --- The running or last command ---

    public bool IsBusy => _run is not null;
    public bool HasActivity => ActivityTitle.Length > 0;
    public string ActivityTitle { get => _activityTitle; private set => Set(ref _activityTitle, value); }
    public string ActivityState { get => _activityState; private set => Set(ref _activityState, value); }
    public string ActivityOutput { get => _activityOutput; private set => Set(ref _activityOutput, value); }
    public bool ActivityFailed { get => _activityFailed; private set => Set(ref _activityFailed, value); }

    public bool IsAsking { get => _isAsking; private set => Set(ref _isAsking, value); }
    public int SecondsLeft => (int)Math.Ceiling(Math.Max((Trial.Timeout - Stopwatch.GetElapsedTime(_appliedAt)).TotalSeconds, 0));
    public string Countdown => $"{SecondsLeft} s";
    public Command Keep { get; }
    public Command Undo { get; }
    public Command HideActivity { get; }

    /// <summary>Reads now and then every few seconds, until <see cref="Pause"/>.</summary>
    public void Resume()
    {
        if (_poll.IsEnabled)
            return;
        _poll.Start();
        _ = PollAsync();
    }

    public void Pause() => _poll.Stop();

    /// <summary>The window is going away; whatever was not kept is undone.</summary>
    public void Close()
    {
        _poll.Stop();
        _countdown.Stop();
        _run?.Undo();
    }

    private async Task PollAsync()
    {
        // A slow read must not pile up others behind it.
        if (_reading.CurrentCount > 0)
            await ReadStatusAsync();
    }

    public async Task ReadStatusAsync()
    {
        await _reading.WaitAsync();
        try
        {
            Show(await Task.Run(_backend.ReadStatus));
            Service.Update(await Task.Run(_backend.ReadService));
            Refresh();
            // Only for its page, because it looks through all processes for other power tools.
            if (SelectedPage == Page.Power)
            {
                Auto.Update(await Task.Run(_backend.ReadAuto), _status!.PowerModeChoices, Label);
                Refresh();
            }
        }
        finally
        {
            _reading.Release();
        }
    }

    private async Task OpenGpuPageAsync()
    {
        // First, because reading the clocks wakes the GPU and would show up in the list.
        await ReadGpuUsersAsync();
        if (_gpu is null && ChangesUnavailable is null)
            await ReadGpuAsync();
    }

    public async Task ReadGpuUsersAsync()
    {
        try
        {
            _gpuUsers = await Task.Run(_backend.ReadGpuUsers);
            GpuUsersState = string.Join(' ', _gpuUsers.Findings.Append(_gpuUsers.Possible).OfType<string>().Prepend(_gpuUsers.Conclusion));
        }
        catch (CommandException e)
        {
            _gpuUsers = null;
            GpuUsersState = e.Message;
        }

        Changed(nameof(GpuUserList), nameof(GpuUsersNote));
    }

    public async Task ReadGpuAsync()
    {
        // One reading after the other: a caller that has just changed something needs one that started afterwards.
        await _readingGpu.WaitAsync();
        try
        {
            await ReadGpuOnceAsync();
        }
        finally
        {
            _readingGpu.Release();
        }
    }

    private async Task ReadGpuOnceAsync()
    {
        IsReadingGpu = true;
        var result = await _backend.ReadFullStatus().Finished;
        _gpu = result.Succeeded ? StatusJson.Gpu(result.Output) : new(null, null, null, null, null, result.Output);
        GpuReadAt = $"Read at {DateTime.Now:HH:mm:ss}";

        Show("core", "Core offset", _gpu.Core);
        Show("memory", "Memory offset", _gpu.Memory);
        Show("max-clock", "Maximum clock", _gpu.MaxClock);
        IsReadingGpu = false;
        Changed(nameof(HasGpuSettings), nameof(HasMaxClock), nameof(GpuReason), nameof(GpuName), nameof(GpuState));

        void Show(string name, string label, Reading? reading)
        {
            var setting = GpuSettings.FirstOrDefault(s => s.Name == name);
            if (reading is null)
            {
                if (setting is not null)
                    GpuSettings.Remove(setting);
                return;
            }

            if (setting is null)
            {
                setting = new(name, label, "MHz") { CanBeConfirmed = name != "max-clock" };
                setting.Edited += Refresh;
                GpuSettings.Add(setting);
            }

            setting.Update(reading);
        }
    }

    public async Task ReadChecksAsync()
    {
        Checks = await Task.Run(_backend.ReadChecks);
        ChecksSummary = Doctor.CoreWorks(Checks)
            ? "Power modes, power limits and charging can be used."
            : "Power modes, power limits or charging cannot be used yet.";
    }

    private void Show(Status status)
    {
        _status = status;

        if (!Modes.Select(m => m.Value).SequenceEqual(status.PowerModeChoices))
        {
            Modes.Clear();
            foreach (var mode in status.PowerModeChoices)
                Modes.Add(new(mode, Label(mode), Change($"Power mode {Label(mode)}", () => ["mode", mode])));
        }

        Each(Modes, m => m.IsActive = m.Value == status.PowerMode);
        Each(ConservationChoices, c => c.IsActive = status.Conservation == (c.Value == "on"));

        if (!Limits.Select(l => l.Name).SequenceEqual(status.PowerLimits.Select(l => l.Name)))
        {
            Limits.Clear();
            foreach (var limit in status.PowerLimits)
            {
                var setting = new Setting(limit.Name, limit.DisplayName ?? limit.Name) { Detail = limit.DisplayName is null ? null : limit.Name };
                setting.Edited += Refresh;
                Limits.Add(setting);
            }
        }

        foreach (var (limit, setting) in status.PowerLimits.Zip(Limits))
            setting.Update(new((int?)limit.Current, limit.Min, limit.Max, limit.Step, limit.Default));

        Changed(nameof(HasStatus), nameof(Machine), nameof(System), nameof(HasBattery), nameof(BatteryReason), nameof(BatteryPercent), nameof(HasPercent),
            nameof(BatteryLevel), nameof(BatteryState), nameof(BatteryWatts), nameof(WattsCaption), nameof(Ac), nameof(HasConservation),
            nameof(ConservationReason), nameof(ChargeType), nameof(ModeReason), nameof(ModeText), nameof(HasLimits), nameof(LimitsReason),
            nameof(LimitsHint), nameof(Fans), nameof(FansReason));
        Refresh();
    }

    private async Task RunAsync(string title, string[] args, bool isTrial, bool asUser)
    {
        if (!CanChange)
            return;

        ActivityTitle = title;
        ActivityState = asUser ? "Running…" : "Waiting for the password dialog and the command…";
        ActivityOutput = "";
        ActivityFailed = false;
        var run = _run = asUser ? _backend.ChangeAsUser(args) : _backend.Change(args, isTrial);
        Changed(nameof(HasActivity));
        Refresh();

        var applied = isTrial && await run.Applied;
        if (applied)
        {
            _appliedAt = Stopwatch.GetTimestamp();
            _countdown.Start();
            IsAsking = true;
            ActivityState = "Active, but not kept yet";
            Refresh();
            if (args[0] == "gpu")
                _ = ReadGpuAsync();
        }

        var result = await run.Finished;
        _countdown.Stop();
        IsAsking = false;

        var undone = applied && result.ExitCode == 1 && result.Output.Contains(Trial.Undone);
        ActivityFailed = !result.Succeeded && !undone;
        ActivityState = result.ExitCode switch
        {
            _ when undone => "Undone",
            null => "Not started",
            0 => "Finished (exit code 0)",
            126 => "The password dialog was closed; nothing was changed (exit code 126)",
            127 => "Not allowed; nothing was changed (exit code 127)",
            { } code => $"Failed (exit code {code})"
        };
        ActivityOutput = result.Output;

        if (args[0] == "cpu-voltage")
            Show(args, result);

        // What the window shows next is what the laptop reports, not what was asked for.
        await ReadStatusAsync();
        if (args[0] == "gpu")
            await ReadGpuAsync();
        if (args[0] == "vrr")
            await Vrr.ReadAsync();
        _run = null;
        Refresh();
    }

    private void Show(string[] args, CommandResult result)
    {
        if (args[1] != "--json")
        {
            // 126 and 127 come from pkexec, before anything ran.
            if (result.ExitCode is null or 126 or 127)
                return;
            // Whether the value was kept is only known after the next reading, so the old number must not stay either.
            _voltageChanged = true;
            _voltage = null;
            Voltage.Discard();
            Voltage.Update(NoVoltage);
        }
        else if (result.Succeeded)
        {
            _voltage = StatusJson.Voltage(result.Output);
            _voltageChanged = false;
            Voltage.Update(_voltage.Offset is { } offset ? offset with { Max = Math.Min(offset.Max ?? 0, 0) } : NoVoltage);
        }

        Changed(nameof(VoltageState));
    }

    private void Answer(bool keep)
    {
        if (keep)
            _run?.Keep();
        else
            _run?.Undo();
        _countdown.Stop();
        IsAsking = false;
        ActivityState = keep ? "Keeping…" : "Undoing…";
        Refresh();
    }

    private string? Why(string key) => _status?.Unavailable.GetValueOrDefault(key) is { } reason ? $"{char.ToUpperInvariant(reason[0])}{reason[1..]}." : null;

    private static string Label(string mode) => $"{char.ToUpperInvariant(mode[0])}{mode[1..].Replace('-', ' ')}";

    private static void Each<T>(IEnumerable<T> items, Action<T> action)
    {
        foreach (var item in items)
            action(item);
    }

    private Command Change(string title, Func<string[]> args, Func<bool>? when = null, bool isTrial = false, bool asUser = false) =>
        Local(() => _ = RunAsync(title, args(), isTrial, asUser), () => CanChange && (when?.Invoke() ?? true));

    private Command Local(Action action, Func<bool>? when = null)
    {
        var command = new Command(action, when);
        _commands.Add(command);
        return command;
    }

    private void Refresh()
    {
        Changed(nameof(IsBusy), nameof(CanChange), nameof(LimitsEnabled), nameof(VoltageState), nameof(VoltageNotApplied));
        _commands.ForEach(c => c.Refresh());
    }
}
