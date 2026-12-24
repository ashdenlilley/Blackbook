using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.Linux;

/// <summary>The "time" command on Linux. It only reads, and the command it times runs with the rights of the user.</summary>
public static class Timing
{
    /// <summary>Returns null for wrong usage.</summary>
    public static int? Run(string[] args, bool isRoot, Sysfs sysfs, TextWriter output, TextWriter error, TimeProvider? time, CancellationToken stop)
    {
        var runs = TimeCommands.DefaultRuns;
        string? label = null, prepare = null, file = null;
        var options = args.TakeWhile(a => a != "--").ToArray();
        var command = args.Skip(options.Length + 1).ToArray();
        for (var i = 0; i < options.Length; i += 2)
        {
            switch (options[i], options.ElementAtOrDefault(i + 1))
            {
                case ("--runs", var value) when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out runs) && runs > 0:
                    break;
                case ("--label", { Length: > 0 } value):
                    label = value;
                    break;
                case ("--prepare", { Length: > 0 } value):
                    prepare = value;
                    break;
                case ("--file", { Length: > 0 } value):
                    file = value;
                    break;
                default:
                    return null;
            }
        }

        if (label is null || command.Length == 0)
            return null;
        if (isRoot)
            throw new CommandException("Do not run this with sudo or as root: the command would get root rights too. The command was not run.");
        if (ModeRun.Resolve(command[0]) is null)
            throw new CommandException($"{command[0]}: command not found. Nothing was run.");

        return TimeCommands.TimeAsync(new Machine(sysfs), label, command, runs, prepare, file, output, error, time, Start, stop).GetAwaiter().GetResult();
    }

    private static Process Start(ProcessStartInfo info)
    {
        info.FileName = ModeRun.Resolve(info.FileName) ?? throw new Win32Exception($"{info.FileName} was not found");
        return ModeRun.StartCommand(info);
    }

    private sealed class Machine(Sysfs sysfs) : IMachine
    {
        private readonly CpuTemperature _temperature = new(sysfs);
        private readonly Power _power = new(sysfs);
        private readonly PowerMode? _mode = PowerMode.Find(sysfs);

        public string? Sensor => _temperature.IsAvailable ? "coretemp, CPU package" : null;
        public string? SensorProblem => _temperature.IsAvailable ? null : CpuTemperature.Unavailable;

        public double? ReadCelsius() => _temperature.Celsius;
        public bool? ReadOnAc() => _power.ReadDrain().OnAc;
        public string? ReadPowerMode() => _mode?.Current;
    }
}
