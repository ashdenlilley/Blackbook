using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Linux;

public static class Program
{
    private const string Help = """
        Blackbook for Linux: power modes, power limits and charging of a Lenovo Legion laptop.

        Usage:
          blackbook status [--json]           Show the machine, power mode, limits, charging and battery
          blackbook mode <name>               Set the power mode
          blackbook run [--mode <name>] -- <command> [args...]
                                              Use a power mode, performance by default, while a command runs
          blackbook auto                      Show the automatic power modes for battery and mains
          blackbook auto on [battery=<mode>] [mains=<mode>]
                                              Switch the mode with the charger; low-power and performance by default
          blackbook auto off                  Stop doing that
          blackbook tuning                    Show the tuning that is loaded at each start
          blackbook tuning save|off [limits] [cpu-voltage] [gpu]
                                              Load the values that are active now at each start, or stop that
          blackbook tuning load               Load it now, also when it was skipped after a freeze
          blackbook service                   Show whether the background service runs
          blackbook limits <name>=<value>...  Set power limits; needs the "custom" power mode
          blackbook conservation on|off       Stop charging early to protect the battery
          blackbook charge-type <name>        Set the charge type, such as Standard or Long_Life
          blackbook gpu [core=<MHz>] [memory=<MHz>] [max-clock=<MHz>|off]
                                              Overclock or undervolt the NVIDIA GPU, on trial
          blackbook gpu reset                 GPU offsets back to 0, no max clock
          blackbook gpu users [--json]        Show which programs have the NVIDIA GPU open; does not wake it
          blackbook cpu-voltage [--json]      Show the CPU voltage offsets and locks; needs root
          blackbook cpu-voltage <mV>|reset    Lower the core and cache voltage, such as -30, or undo it
          blackbook vrr                       Show the variable refresh rate of the built-in screen
          blackbook vrr automatic|always|never
                                              Set when it is used; KDE Plasma on Wayland only, without sudo
          blackbook reset                     Firmware default limits, then the balanced mode, then "gpu reset"
          blackbook measure --label <text> [--minutes <n>] [--file <path>]
                                              Measure the battery drain and save the result
          blackbook compare <label>... [--file <path>]...
                                              Show all runs with these labels side by side
          blackbook time --label <text> [--runs <n>] [--prepare <command>] [--file <path>] -- <command> [args...]
                                              Time a command several times, with the CPU temperature
          blackbook compare-times <label>... [--file <path>]...
                                              Show all timed tests with these labels side by side
          blackbook doctor                    Check what this system still needs; changes nothing

        Options:
          --dry-run   Check a change and show it without writing anything
          --version   Show the version
          --help      Show this help

        "status" lists the names and values that this laptop accepts. Changes need root, except for "vrr".
        "run" runs the command as you, not as root, and returns its exit code. It asks for the password
        once, at the start, and sets the previous mode again however the command ends.
        "gpu" undoes the change after 30 seconds unless you type "keep". core and memory are offsets.
        A max clock together with a positive core offset is an undervolt. The memory offset counts
        double: memory=1000 raises the memory clock by about 500 MHz.
        "cpu-voltage" undoes a new offset after 30 seconds unless you type "keep". An offset that is
        too low can freeze the laptop and lose unsaved work, also hours later. A restart clears it
        unless you save it with "tuning save".
        "measure" takes 15 minutes by default and only works on battery. Results go to
        blackbook-measurements.jsonl in your home directory unless --file says otherwise.
        "time" runs the command 3 times by default, as you, and does not show its output. "--prepare" runs
        in a shell before each run and is not timed. Results go to blackbook-times.jsonl.
        Exit codes: 0 done, 1 refused, failed or undone, 2 wrong usage.
        """;

    public static int Main(string[] args)
    {
        if (Elevation.Refusal(args) is { } refusal)
        {
            Console.Error.WriteLine(refusal);
            return 1;
        }

        // Ctrl+C between two writes would skip the restore; every command that writes ends by itself within seconds.
        // Only "measure", "time" and tuning trials listen to the token.
        var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        return Run(args, new Sysfs(), Console.Out, Console.Error, Console.In, stop: stop.Token);
    }

    public static int Run(string[] args, Sysfs sysfs, TextWriter output, TextWriter error, TextReader? input = null, TimeProvider? time = null, CancellationToken stop = default, Func<string, INvidiaGpu>? openGpu = null, ModeRun? modeRun = null, AutoMode? autoMode = null, Vrr? vrr = null)
    {
        openGpu ??= Nvml.Open;
        try
        {
            // What follows "--" belongs to the command of "run" or "time".
            var own = args.TakeWhile(a => a != "--").ToArray();
            var dryRun = own.Contains("--dry-run");
            switch (own.Where(a => a != "--dry-run").Concat(args.Skip(own.Length)).ToArray())
            {
                case [] or ["--help" or "-h" or "help"]:
                    output.WriteLine(Help);
                    return 0;
                case ["--version"]:
                    output.WriteLine(typeof(Program).Assembly.GetName().Version);
                    return 0;
                case ["status"]:
                    Status.Read(sysfs, openGpu).Print(output);
                    return 0;
                case ["status", "--json"]:
                    output.WriteLine(Status.Read(sysfs, openGpu).ToJson());
                    return 0;
                case ["mode", var name]:
                    var mode = FindMode(sysfs);
                    Apply(mode.Current == name ? [] : [mode.Set(name)]);
                    return 0;
                case ["run", "--", .. var command]:
                    return (modeRun ?? new()).Run(ModeRun.DefaultMode, command, dryRun, sysfs, output, error, stop);
                case ["run", "--mode", var name, "--", .. var command]:
                    return (modeRun ?? new()).Run(name, command, dryRun, sysfs, output, error, stop);
                case [ModeRun.Helper, var name] when !dryRun:
                    return ModeRun.Hold(name, sysfs, output, (modeRun ?? new()).WaitForCaller, stop);
                case ["auto", .. var options]:
                    return (autoMode ?? new()).Run(options, dryRun, sysfs, output) ?? WrongUsage();
                case ["vrr", .. var options]:
                    return (vrr ?? new()).Run(options, dryRun, sysfs, output) ?? WrongUsage();
                case ["limits", .. var limits] when limits.Length > 0 && limits.All(l => l.Contains('=')):
                    var planned = PlanLimits(sysfs, limits);
                    return TuningState.ByHand(sysfs, dryRun, () =>
                    {
                        Apply(planned);
                        return 0;
                    }, TuningKind.CustomMode);
                case ["tuning", .. var options]:
                    return TuningCommands.Run(options, dryRun, (autoMode ?? new()).IsRoot, sysfs, openGpu, output) ?? WrongUsage();
                case ["service", .. var options] when !dryRun:
                    return ServiceHost.Run(options, sysfs, openGpu, output) ?? WrongUsage();
                case ["conservation", "on" or "off"]:
                    Apply(new Power(sysfs).SetConservation(args.Contains("on")) is { } change ? [change] : []);
                    return 0;
                case ["charge-type", var type]:
                    var power = new Power(sysfs);
                    Apply(power.ChargeType == type ? [] : [power.SetChargeType(type)]);
                    return 0;
                case ["cpu-voltage", .. var options]:
                    return options switch
                    {
                        [] or ["--json"] => ChangeVoltage(),
                        ["reset"] => AsReset(ChangeVoltage, TuningKind.CpuVoltage),
                        _ => TuningState.ByHand(sysfs, dryRun, ChangeVoltage, TuningKind.CpuVoltage)
                    };

                    int ChangeVoltage() => CpuVoltage.Run(options, dryRun, sysfs, input ?? TextReader.Null, output, time, stop) ?? WrongUsage();
                case ["reset"]:
                    return AsReset(() =>
                    {
                        var exitCode = 1;
                        try
                        {
                            exitCode = Reset(sysfs, dryRun, output, error);
                        }
                        catch (CommandException e)
                        {
                            error.WriteLine(e.Message);
                        }
                        return Math.Max(exitCode, Gpu.ResetIfPresent(dryRun, sysfs, openGpu, output, error));
                    }, TuningKind.CustomMode, TuningKind.GpuOverclock);
                case ["gpu", "reset"]:
                    return AsReset(() => Gpu.Reset(dryRun, sysfs, openGpu, output, error), TuningKind.GpuOverclock);
                case ["gpu", "users"] when !dryRun:
                    return GpuUsers.Run(json: false, sysfs, output);
                case ["gpu", "users", "--json"] when !dryRun:
                    return GpuUsers.Run(json: true, sysfs, output);
                case ["gpu", .. var settings] when settings.Length > 0 && settings.All(s => s.Contains('=')):
                    return TuningState.ByHand(sysfs, dryRun, () => Gpu.Set(settings, dryRun, sysfs, openGpu, input ?? TextReader.Null, output, time, stop), TuningKind.GpuOverclock);
                case ["doctor"] when !dryRun:
                    return Doctor.Run(sysfs, output);
                case ["measure", .. var options] when !dryRun:
                    return Measure(options);
                case ["compare", .. var options] when !dryRun:
                    return Compare(options, BatteryCommands.Compare);
                case ["time", .. var options] when !dryRun:
                    return Timing.Run(options, (modeRun ?? new()).IsRoot, sysfs, output, error, time, stop) ?? WrongUsage();
                case ["compare-times", .. var options] when !dryRun:
                    return Compare(options, TimeCommands.Compare);
                default:
                    return WrongUsage();
            }

            int WrongUsage()
            {
                error.WriteLine("Wrong usage. See \"blackbook --help\".");
                return 2;
            }

            // Even a reset that partly failed must not be reverted by the background service.
            int AsReset(Func<int> reset, params TuningKind[] kinds)
            {
                var exitCode = 0;
                TuningState.ByHand(sysfs, dryRun, () =>
                {
                    exitCode = reset();
                    return 0;
                }, kinds);
                if (SavedTuning.Read(sysfs) is { } saved && kinds.Where(k => saved.Describe(k) is not null).Select(SavedTuning.NameOf).ToArray() is { Length: > 0 } names)
                    output.WriteLine($"Saved tuning ({string.Join(", ", names)}) comes back at the next start{(kinds.Contains(TuningKind.CustomMode) && UsesCustom() ? " or change of the charger" : "")}. To forget it: sudo blackbook tuning off");
                return exitCode;

                bool UsesCustom() => AutoMode.Read(sysfs).Settings is { } auto && (auto.Battery == PowerMode.Custom || auto.Mains == PowerMode.Custom);
            }

            int Measure(string[] options)
            {
                var minutes = BatteryCommands.DefaultMinutes;
                string? label = null, file = null;
                for (var i = 0; i < options.Length; i += 2)
                {
                    switch (options[i], options.ElementAtOrDefault(i + 1))
                    {
                        case ("--minutes", var value) when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out minutes) && minutes > 0:
                            break;
                        case ("--label", { Length: > 0 } value):
                            label = value;
                            break;
                        case ("--file", { Length: > 0 } value):
                            file = value;
                            break;
                        default:
                            return WrongUsage();
                    }
                }

                return label is null
                    ? WrongUsage()
                    : BatteryCommands.MeasureAsync(new Power(sysfs).ReadDrain, label, minutes, file, output, error, time, stop).GetAwaiter().GetResult();
            }

            int Compare(string[] options, Func<IReadOnlyCollection<string>, IReadOnlyCollection<string>, TextWriter, TextWriter, int> compare)
            {
                var labels = new List<string>();
                var files = new List<string>();
                for (var i = 0; i < options.Length; i++)
                {
                    if (options[i] != "--file")
                        labels.Add(options[i]);
                    else if (++i < options.Length)
                        files.Add(options[i]);
                    else
                        return WrongUsage();
                }

                return labels.Count == 0 || labels.Any(l => l.StartsWith("--")) ? WrongUsage() : compare(labels, files, output, error);
            }

            void Apply(IReadOnlyList<Change> changes)
            {
                if (!dryRun)
                    Changes.Apply(sysfs, changes);
                if (changes.Count == 0)
                    output.WriteLine("Already set; nothing to change.");
                foreach (var change in changes)
                    output.WriteLine((dryRun ? "Would set " : "Set ") + change);
            }
        }
        catch (CommandException e)
        {
            error.WriteLine(e.Message);
            return 1;
        }
    }

    private static PowerMode FindMode(Sysfs sysfs) =>
        PowerMode.Find(sysfs) ?? throw new CommandException($"The power mode is {PowerMode.Unavailable}.");

    private static IReadOnlyList<Change> PlanLimits(Sysfs sysfs, string[] requests)
    {
        var limits = PowerLimit.FindAll(sysfs);
        if (limits.Count == 0)
            throw new CommandException($"Power limits are {PowerLimit.Unavailable}.");

        var changes = new List<Change>();
        var refusals = new List<string>();
        var names = new HashSet<string>();
        foreach (var request in requests)
        {
            var parts = request.Split('=', 2);
            if (limits.FirstOrDefault(l => l.Name == parts[0]) is not { } limit)
                refusals.Add($"{parts[0]}: not offered. Limits: {string.Join(", ", limits.Select(l => l.Name))}");
            else if (!names.Add(limit.Name))
                refusals.Add($"{limit.Name}: given more than once");
            else if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                refusals.Add($"{limit.Name}: \"{parts[1]}\" is not a whole number");
            else if (limit.Refusal(value) is { } refusal)
                refusals.Add(refusal);
            else if (limit.Current != value)
                changes.Add(limit.Set(sysfs, value));
        }

        if (refusals.Count > 0)
            throw new CommandException(string.Join(Environment.NewLine, refusals) + Environment.NewLine + "Nothing was changed.");

        if (PowerMode.Find(sysfs)?.Current != PowerMode.Custom)
            throw new CommandException("Power limits only work in the \"custom\" power mode; run \"blackbook mode custom\" first. Nothing was changed.");

        return changes;
    }

    private static int Reset(Sysfs sysfs, bool dryRun, TextWriter output, TextWriter error)
    {
        var mode = FindMode(sysfs);
        var original = mode.Current;
        var balanced = mode.Set(PowerMode.Balanced);

        var limits = PowerLimit.FindAll(sysfs);
        var problems = limits
            .Select(l => l.Range.DefaultValue is { } value ? l.Refusal(value) : $"{l.Name}: the firmware does not report a default")
            .OfType<string>()
            .ToList();
        var resettable = limits.Where(l => l.Range.DefaultValue is { } value && l.Refusal(value) is null).ToArray();

        if (!dryRun)
            Changes.CheckWritable(sysfs, resettable.Select(l => l.Path).Append(mode.Path));

        try
        {
            if (resettable.Length > 0)
            {
                var custom = mode.Set(PowerMode.Custom);
                if (dryRun)
                {
                    foreach (var limit in resettable)
                        output.WriteLine($"Would set {limit.Name} to its default {limit.Range.DefaultValue} in the custom mode");
                }
                else
                {
                    if (original != PowerMode.Custom)
                        Changes.Apply(sysfs, [custom]);

                    // Read again: outside the custom mode the driver shows the limits of the active mode.
                    var changes = PowerLimit.FindAll(sysfs)
                        .Where(l => resettable.Any(r => r.Name == l.Name) && l.Current != l.Range.DefaultValue)
                        .Select(l => l.Set(sysfs, l.Range.DefaultValue!.Value))
                        .ToArray();
                    Changes.Apply(sysfs, changes);
                    foreach (var limit in resettable)
                        output.WriteLine($"{limit.Name} is at its default {limit.Range.DefaultValue}");
                }
            }
        }
        catch (CommandException e)
        {
            problems.Add(e.Message);
        }

        // Always end here, even after a failure above: entering balanced makes the firmware drop custom limits.
        if (!dryRun)
        {
            try
            {
                Changes.Apply(sysfs, [balanced]);
            }
            catch (CommandException e)
            {
                throw new CommandException(string.Join(Environment.NewLine, problems.Append(e.Message)));
            }
        }

        output.WriteLine(dryRun ? "Would set the power mode to balanced" : "The power mode is balanced");

        if (problems.Count == 0)
            return 0;

        error.WriteLine("Not every limit was reset:");
        problems.ForEach(error.WriteLine);
        return 1;
    }
}
