using System;
using System.Runtime.InteropServices;
using LenovoLegionToolkit.Tuning;
using Microsoft.Win32.SafeHandles;

namespace LenovoLegionToolkit.CLI;

/// <summary>
/// Reads the laptop battery straight from its driver, the same source the app uses. Going through the app instead would
/// need it to run, and its own power draw would then be part of every measurement.
/// </summary>
public sealed class Battery : IDisposable
{
    private static readonly Guid BatteryInterface = new("72631e54-78a4-11d0-bcf7-00aa00b7b32a");

    private const uint IOCTL_BATTERY_QUERY_TAG = 0x294040;
    private const uint IOCTL_BATTERY_QUERY_INFORMATION = 0x294044;
    private const uint IOCTL_BATTERY_QUERY_STATUS = 0x29404C;

    private readonly SafeFileHandle? _handle;
    private readonly uint _fullCapacity;

    public Battery()
    {
        foreach (var path in FindPaths())
        {
            // GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, OPEN_EXISTING
            var handle = CreateFile(path, 0xC0000000, 3, 0, 3, 0, 0);
            if (!handle.IsInvalid && IsLaptopBattery(handle, out _fullCapacity))
            {
                _handle = handle;
                return;
            }

            handle.Dispose();
        }
    }

    /// <summary>Reads nothing but the status, to keep the measurement light.</summary>
    public BatteryReading Read()
    {
        // BATTERY_WAIT_STATUS { BatteryTag, Timeout, PowerState, LowCapacity, HighCapacity }
        // BATTERY_STATUS { PowerState, Capacity, Voltage, Rate }
        var status = new uint[4];
        return _handle is not null && TryGetTag(_handle, out var tag) && Query(_handle, IOCTL_BATTERY_QUERY_STATUS, [tag, 0, 0, 0, 0], status)
            ? BatteryReading.FromWindows(status[0], status[1], (int)status[3], _fullCapacity)
            : new(null, null, null, null);
    }

    public void Dispose() => _handle?.Dispose();

    /// <summary>Leaves out mice, uninterruptible power supplies and batteries that do not report in milliwatts.</summary>
    private static bool IsLaptopBattery(SafeFileHandle handle, out uint fullCapacity)
    {
        const uint systemBattery = 0x80000000, capacityRelative = 0x40000000, isShortTerm = 0x20000000;

        // BATTERY_QUERY_INFORMATION { BatteryTag, InformationLevel = BatteryInformation, AtRate }
        // BATTERY_INFORMATION { Capabilities, Technology, Chemistry, DesignedCapacity, FullChargedCapacity,
        //                       DefaultAlert1, DefaultAlert2, CriticalBias, CycleCount }
        var info = new uint[9];
        var found = TryGetTag(handle, out var tag)
            && Query(handle, IOCTL_BATTERY_QUERY_INFORMATION, [tag, 0, 0], info)
            && (info[0] & (systemBattery | capacityRelative | isShortTerm)) == systemBattery;
        fullCapacity = info[4];
        return found;
    }

    private static bool TryGetTag(SafeFileHandle handle, out uint tag)
    {
        var tags = new uint[1];
        var found = Query(handle, IOCTL_BATTERY_QUERY_TAG, [0], tags) && tags[0] != 0;
        tag = tags[0];
        return found;
    }

    private static string[] FindPaths()
    {
        if (CM_Get_Device_Interface_List_Size(out var length, BatteryInterface, null, 0) != 0)
            return [];

        var paths = new char[length];
        return CM_Get_Device_Interface_List(BatteryInterface, null, paths, length, 0) == 0
            ? new string(paths).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            : [];
    }

    private static bool Query(SafeFileHandle handle, uint code, uint[] input, uint[] output) =>
        DeviceIoControl(handle, code, input, input.Length * sizeof(uint), output, output.Length * sizeof(uint), out _, 0);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_List_SizeW", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_List_Size(out uint length, in Guid interfaceClass, string? deviceId, uint flags);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_ListW", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_List(in Guid interfaceClass, string? deviceId, [Out] char[] buffer, uint length, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, uint[] input, int inputSize, [Out] uint[] output, int outputSize, out uint returned, nint overlapped);
}
