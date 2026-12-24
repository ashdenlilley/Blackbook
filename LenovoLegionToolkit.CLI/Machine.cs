using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using LenovoLegionToolkit.Tuning;

namespace LenovoLegionToolkit.CLI;

/// <summary>
/// Reads the laptop for a timed test, without the app. The temperature and the power mode come from the Lenovo firmware
/// through the same WMI calls that the app makes. Windows usually only allows them with administrator rights.
/// </summary>
public sealed class Machine : IMachine, IDisposable
{
    private const uint CpuCurrentTemperature = 0x05040000;

    private readonly Battery _battery = new();
    private readonly ManagementObject? _sensors;
    private readonly ManagementObject? _gameZone;

    public string? Sensor { get; }
    public string? SensorProblem { get; }

    public Machine()
    {
        var isDenied = false;
        _sensors = Find("LENOVO_OTHER_METHOD", ref isDenied);
        _gameZone = Find("LENOVO_GAMEZONE_DATA", ref isDenied);

        // Also asks for the value once: the class can exist without this sensor, and access may only be refused here.
        if (Call(_sensors, ref isDenied, "GetFeatureValue", "Value", ("IDs", CpuCurrentTemperature)) is > 0)
            Sensor = "Lenovo firmware";
        else
            SensorProblem = isDenied || !Environment.IsPrivilegedProcess
                ? "Windows usually only allows reading it with administrator rights; see \"Time a command\" in docs/linux.md."
                : "The Lenovo firmware does not report it.";
    }

    public double? ReadCelsius()
    {
        var isDenied = false;
        // The firmware returns 0 when it has no value.
        return Sensor is not null && Call(_sensors, ref isDenied, "GetFeatureValue", "Value", ("IDs", CpuCurrentTemperature)) is > 0 and var celsius ? celsius : null;
    }

    public bool? ReadOnAc() => _battery.Read().OnAc;

    public string? ReadPowerMode()
    {
        var isDenied = false;
        return Call(_gameZone, ref isDenied, "GetSmartFanMode", "Data") is { } mode ? TimeCommands.PowerModeName(mode) : null;
    }

    public void Dispose()
    {
        _battery.Dispose();
        _sensors?.Dispose();
        _gameZone?.Dispose();
    }

    private static ManagementObject? Find(string name, ref bool isDenied)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", $"SELECT * FROM {name}");
            using var found = searcher.Get();
            return found.Cast<ManagementObject>().FirstOrDefault();
        }
        catch (Exception e) when (IsUnavailable(e, ref isDenied))
        {
            return null;
        }
    }

    private static int? Call(ManagementObject? source, ref bool isDenied, string method, string result, params IReadOnlyList<(string Name, object Value)> arguments)
    {
        if (source is null)
            return null;

        try
        {
            using var input = arguments.Count > 0 ? source.GetMethodParameters(method) : null;
            foreach (var (name, value) in arguments)
                input![name] = value;
            using var output = source.InvokeMethod(method, input, null);
            return output is null ? null : Convert.ToInt32(output[result]);
        }
        catch (Exception e) when (IsUnavailable(e, ref isDenied))
        {
            return null;
        }
    }

    private static bool IsUnavailable(Exception e, ref bool isDenied)
    {
        isDenied |= e is UnauthorizedAccessException or ManagementException { ErrorCode: ManagementStatus.AccessDenied };
        return e is UnauthorizedAccessException or ManagementException or COMException or InvalidCastException or OverflowException;
    }
}
