using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace LenovoLegionToolkit.Linux;

public enum GpuClock
{
    Core = 0, // NVML_CLOCK_GRAPHICS
    Memory = 2 // NVML_CLOCK_MEM
}

public readonly record struct ClockOffset(int Current, int Min, int Max);

/// <param name="unsupported">The driver does not have this feature, so nothing can have been set with it either.</param>
public sealed class GpuException(string message, bool unsupported = false) : Exception(message)
{
    public bool Unsupported { get; } = unsupported;
}

/// <summary>One NVIDIA GPU. Everything except the plain properties throws <see cref="GpuException"/>.</summary>
public interface INvidiaGpu : IDisposable
{
    string? Name { get; }
    string? DriverVersion { get; }
    double? Watts { get; }
    double? LimitWatts { get; }

    /// <summary>The driver only lets root change clocks.</summary>
    bool MayWrite { get; }

    ClockOffset ReadOffset(GpuClock clock);
    void SetOffset(GpuClock clock, int megahertz);

    /// <summary>Core clocks in MHz that the driver accepts as limits, in ascending order.</summary>
    IReadOnlyList<int> SupportedClocks();

    /// <summary>NVML has no function that reads these limits back.</summary>
    void LockClocks(int min, int max);
    void UnlockClocks();
}

/// <summary>NVIDIA's management library, which comes with the driver. Declarations follow nvml.h.</summary>
public sealed class Nvml : INvidiaGpu
{
    private const string Library = "libnvidia-ml.so.1";

    private const int Success = 0;
    private const int NotSupported = 3;
    private const int InsufficientSize = 7;
    private const int DriverNotLoaded = 9;
    private const int ArgumentVersionMismatch = 25;

    private readonly IntPtr _device;

    private Nvml(IntPtr device) => _device = device;

    /// <param name="address">PCI address, such as 0000:01:00.0.</param>
    public static INvidiaGpu Open(string address)
    {
        Check(nvmlInit_v2);
        try
        {
            var device = IntPtr.Zero;
            Check(() => nvmlDeviceGetHandleByPciBusId_v2(address, out device));
            return new Nvml(device);
        }
        catch
        {
            _ = nvmlShutdown();
            throw;
        }
    }

    public string? Name => Text(96, (text, size) => nvmlDeviceGetName(_device, text, size));
    public string? DriverVersion => Text(80, nvmlSystemGetDriverVersion);
    public double? Watts => nvmlDeviceGetPowerUsage(_device, out var milliwatts) == Success ? milliwatts / 1e3 : null;
    public double? LimitWatts => nvmlDeviceGetEnforcedPowerLimit(_device, out var milliwatts) == Success ? milliwatts / 1e3 : null;
    public bool MayWrite => Environment.IsPrivilegedProcess;

    public ClockOffset ReadOffset(GpuClock clock)
    {
        var info = new ClockOffsetInfo(clock);
        Check(() => nvmlDeviceGetClockOffsets(_device, ref info));
        return new(info.Offset, info.Min, info.Max);
    }

    public void SetOffset(GpuClock clock, int megahertz)
    {
        var info = new ClockOffsetInfo(clock) { Offset = megahertz };
        Check(() => nvmlDeviceSetClockOffsets(_device, ref info));
    }

    public IReadOnlyList<int> SupportedClocks() =>
        List((ref uint count, uint[]? clocks) => nvmlDeviceGetSupportedMemoryClocks(_device, ref count, clocks))
            .SelectMany(memory => List((ref uint count, uint[]? clocks) => nvmlDeviceGetSupportedGraphicsClocks(_device, memory, ref count, clocks)))
            .Select(clock => (int)clock)
            .Distinct()
            .Order()
            .ToArray();

    public void LockClocks(int min, int max) => Check(() => nvmlDeviceSetGpuLockedClocks(_device, (uint)min, (uint)max));

    public void UnlockClocks() => Check(() => nvmlDeviceResetGpuLockedClocks(_device));

    public void Dispose() => _ = nvmlShutdown();

    private static void Check(Func<int> call)
    {
        int result;
        try
        {
            result = call();
        }
        catch (DllNotFoundException)
        {
            throw new GpuException($"the NVIDIA driver is not installed ({Library} not found)", unsupported: true);
        }
        catch (EntryPointNotFoundException)
        {
            throw new GpuException("this NVIDIA driver is too old for it (offsets need version 555 or newer)", unsupported: true);
        }

        if (result == Success)
            return;

        var reason = Marshal.PtrToStringUTF8(nvmlErrorString(result)) ?? "unknown error";
        throw new GpuException($"the NVIDIA driver says \"{reason}\"", result is NotSupported or DriverNotLoaded or ArgumentVersionMismatch);
    }

    private static string? Text(int size, Func<byte[], uint, int> read)
    {
        var text = new byte[size];
        return read(text, (uint)size) == Success ? Encoding.UTF8.GetString(text).Split('\0')[0] : null;
    }

    private delegate int ListCall(ref uint count, uint[]? items);

    private static uint[] List(ListCall read)
    {
        uint count = 0;
        Check(() => read(ref count, null) is var result && result == InsufficientSize ? Success : result);
        var items = new uint[count];
        if (count > 0)
            Check(() => read(ref count, items));
        return items[..(int)count];
    }

    /// <summary>nvmlClockOffset_v1_t for performance state 0, the one a GPU under load runs in.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ClockOffsetInfo(GpuClock clock)
    {
        public uint Version = 24 | 1 << 24; // NVML_STRUCT_VERSION: size of the struct, then the version in the top byte.
        public int Clock = (int)clock;
        public int PerformanceState;
        public int Offset;
        public int Min;
        public int Max;
    }

#pragma warning disable IDE1006 // Names of the native functions.
    // Skips the directory of the program itself: it runs as root, and the driver installs the library system-wide.
    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlInit_v2();

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlShutdown();

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr nvmlErrorString(int result);

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlSystemGetDriverVersion([Out] byte[] version, uint length);

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetHandleByPciBusId_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string address, out IntPtr device);

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetName(IntPtr device, [Out] byte[] name, uint length);

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr device, out uint milliwatts);

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetClockOffsets(IntPtr device, ref ClockOffsetInfo info);

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceSetClockOffsets(IntPtr device, ref ClockOffsetInfo info);

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetSupportedMemoryClocks(IntPtr device, ref uint count, [Out] uint[]? clocks);

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetSupportedGraphicsClocks(IntPtr device, uint memoryClock, ref uint count, [Out] uint[]? clocks);

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceSetGpuLockedClocks(IntPtr device, uint min, uint max);

    [DllImport(Library), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceResetGpuLockedClocks(IntPtr device);
#pragma warning restore IDE1006
}
