using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace LenovoLegionToolkit.Linux;

[Flags]
public enum ServiceEvent
{
    None = 0,
    /// <summary>A charger or battery reports something.</summary>
    Power = 1,
    /// <summary>The system woke up from sleep, or its clock was set.</summary>
    Wake = 2,
    /// <summary>The driver for power modes or limits appeared.</summary>
    Driver = 4,
    /// <summary>Something changed the power mode.</summary>
    Mode = 8,
    /// <summary>The saved settings changed.</summary>
    Settings = 16,
    /// <summary>The user asks to load the saved tuning again.</summary>
    Load = 32,
    /// <summary>A program opened the NVIDIA GPU, so it is awake.</summary>
    Gpu = 64,
    Stop = 128
}

/// <summary>
/// Everything that the background service waits for, in one poll(): messages of the kernel, and changes of a few files.
/// Nothing is read in intervals.
/// </summary>
public sealed class ServiceEvents : IDisposable
{
    private const string GpuNode = "nvidia0";

    private readonly Sysfs _sysfs;
    private readonly int _messages;
    private readonly int _clock;
    private readonly int _stop;
    private readonly int _wake;
    private readonly int _files;
    private readonly byte[] _buffer = new byte[16 * 1024];
    private readonly int _settingsFolder;
    private readonly int _runFolder;
    private readonly PollRequest[] _requests;

    private int _devices = -1;
    private int _gpu = -1;
    private ServiceEvent _found;

    public ServiceEvents(Sysfs sysfs)
    {
        _sysfs = sysfs;
        _messages = Check(socket(Netlink, Datagram | CloseOnExec | NonBlocking, KernelMessages));
        Check(bind(_messages, new() { Family = Netlink, Groups = KernelGroup }, Marshal.SizeOf<Address>()));
        _clock = Check(timerfd_create(RealTime, CloseOnExec | NonBlocking));
        // It never expires, but the kernel cancels it when the system wakes up or the clock is set.
        Check(timerfd_settime(_clock, AbsoluteTime | CancelOnSet, new() { Seconds = long.MaxValue }, 0));
        _stop = Check(eventfd(0, CloseOnExec | NonBlocking));

        _wake = Check(eventfd(0, CloseOnExec | NonBlocking));

        _files = Check(inotify_init1(CloseOnExec | NonBlocking));
        _settingsFolder = Watch(Path.GetDirectoryName(AutoMode.ConfigFile)!, MovedTo | Deleted | ClosedAfterWrite);
        _runFolder = Watch(Path.GetDirectoryName(TuningState.LoadRequest)!, MovedTo);

        _requests =
        [
            new() { File = _messages, Events = Readable }, new() { File = _clock, Events = Readable }, new() { File = _stop, Events = Readable },
            new() { File = _files, Events = Readable }, new() { File = -1, Events = Urgent }, new() { File = _wake, Events = Readable }
        ];
        WatchMode();
    }

    /// <summary>Whether programs that open the NVIDIA GPU matter. Only then are they looked at.</summary>
    public void WatchGpu(bool wanted)
    {
        if (wanted && _devices < 0)
        {
            // The driver may create its files late, so their folder is watched too, but only for new files.
            _devices = Watch("dev", Created);
            _gpu = WatchGpuNode();
        }
        else if (!wanted && _devices >= 0)
        {
            Unwatch(ref _devices);
            Unwatch(ref _gpu);
        }
    }

    /// <summary>Forgets that the GPU was opened until now, because it was this program.</summary>
    public void ForgetGpu()
    {
        _found |= Collect(0) & ~ServiceEvent.Gpu;
        _found &= ~ServiceEvent.Gpu;
    }

    /// <summary>Sleeps until something happens or the time is up.</summary>
    public ServiceEvent Wait(TimeSpan timeout)
    {
        for (var clock = Stopwatch.StartNew(); _found == ServiceEvent.None;)
        {
            var left = timeout - clock.Elapsed;
            _found = Collect(left > TimeSpan.Zero ? (int)Math.Ceiling(left.TotalMilliseconds) : 0);
            if (left <= TimeSpan.Zero)
                break;
        }

        var found = _found;
        _found = ServiceEvent.None;
        return found;
    }

    /// <summary>Ends every wait, from any thread.</summary>
    public void Stop() => write(_stop, BitConverter.GetBytes(1L), 8);

    /// <summary>Reports <see cref="ServiceEvent.Wake"/>, from any thread.</summary>
    public void WakeUp() => write(_wake, BitConverter.GetBytes(1L), 8);

    public void Dispose()
    {
        foreach (var request in _requests)
        {
            if (request.File >= 0)
                close(request.File);
        }
    }

    /// <summary>What a kernel message, "change@/devices/...\0ACTION=change\0SUBSYSTEM=power_supply\0...", is about.</summary>
    public static ServiceEvent Classify(ReadOnlySpan<byte> message) =>
        message.IndexOf("\0SUBSYSTEM=power_supply\0"u8) >= 0 ? ServiceEvent.Power
        : message.IndexOf("\0SUBSYSTEM=platform-profile\0"u8) >= 0 || message.IndexOf("\0SUBSYSTEM=firmware-attributes\0"u8) >= 0 ? ServiceEvent.Driver
        : ServiceEvent.None;

    private ServiceEvent Collect(int milliseconds)
    {
        if (poll(_requests, (nuint)_requests.Length, milliseconds) < 0 && Marshal.GetLastPInvokeError() != InterruptedCall)
            throw new Win32Exception();

        var found = ServiceEvent.None;
        if (_requests[0].Result != 0)
            found |= ReadMessages();
        // Fails with "canceled", and is then armed again.
        if (_requests[1].Result != 0)
        {
            read(_clock, _buffer, 8);
            found |= ServiceEvent.Wake;
        }
        if (_requests[2].Result != 0)
            found |= ServiceEvent.Stop;
        if (_requests[5].Result != 0)
        {
            read(_wake, _buffer, 8);
            found |= ServiceEvent.Wake;
        }
        if (_requests[3].Result != 0)
            found |= ReadFiles();
        if (_requests[4].Result != 0 || found.HasFlag(ServiceEvent.Driver))
        {
            WatchMode();
            found |= ServiceEvent.Mode;
        }

        return found;
    }

    private ServiceEvent ReadMessages()
    {
        var found = ServiceEvent.None;
        while (true)
        {
            var length = recv(_messages, _buffer, (nuint)_buffer.Length, 0);
            if (length >= 0)
                found |= Classify(_buffer.AsSpan(0, (int)length));
            else if (Marshal.GetLastPInvokeError() == MessagesLost)
                found |= ServiceEvent.Power | ServiceEvent.Driver;
            else
                return found;
        }
    }

    private ServiceEvent ReadFiles()
    {
        var found = ServiceEvent.None;
        while (read(_files, _buffer, (nuint)_buffer.Length) is > 0 and var length)
        {
            for (var at = 0; at < length;)
            {
                var watch = BitConverter.ToInt32(_buffer, at);
                var size = BitConverter.ToInt32(_buffer, at + 12);
                var name = Encoding.UTF8.GetString(_buffer, at + 16, size).TrimEnd('\0');
                at += 16 + size;

                if (watch == -1)
                    found |= ServiceEvent.Settings | ServiceEvent.Load; // Messages were lost; both only look at files.
                else if (watch == _settingsFolder && !name.EndsWith(".new"))
                    found |= ServiceEvent.Settings;
                else if (watch == _runFolder && name == Path.GetFileName(TuningState.LoadRequest))
                    found |= ServiceEvent.Load;
                else if (watch == _gpu && _gpu >= 0)
                    found |= ServiceEvent.Gpu;
                else if (watch == _devices && name == GpuNode)
                {
                    _gpu = WatchGpuNode();
                    found |= ServiceEvent.Gpu;
                }
            }
        }

        return found;
    }

    /// <summary>The kernel reports a change as "urgent", once after each read.</summary>
    private void WatchMode()
    {
        ref var request = ref _requests[4];
        if (request.File >= 0)
            close(request.File);
        request.File = open(_sysfs.FullPath(PowerMode.LegacyPath), CloseOnExec);
        if (request.File >= 0)
            read(request.File, _buffer, 64);
    }

    private int WatchGpuNode() => inotify_add_watch(_files, _sysfs.FullPath($"dev/{GpuNode}"), Opened);

    private int Watch(string folder, uint events) => Check(inotify_add_watch(_files, _sysfs.FullPath(folder), events));

    private void Unwatch(ref int watch)
    {
        if (watch >= 0)
            inotify_rm_watch(_files, watch);
        watch = -1;
    }

    private static int Check(int result) => result >= 0 ? result : throw new CommandException($"Events cannot be received: {new Win32Exception().Message}.");

    private const int Netlink = 16;
    private const int KernelMessages = 15;
    private const uint KernelGroup = 1;
    private const int Datagram = 2;
    private const int CloseOnExec = 0x80000;
    private const int NonBlocking = 0x800;
    private const int RealTime = 0;
    private const int AbsoluteTime = 1;
    private const int CancelOnSet = 2;
    private const short Readable = 1;
    private const short Urgent = 2;
    private const int InterruptedCall = 4;
    private const int MessagesLost = 105;
    private const uint ClosedAfterWrite = 0x8;
    private const uint Opened = 0x20;
    private const uint MovedTo = 0x80;
    private const uint Created = 0x100;
    private const uint Deleted = 0x200;

    [DllImport("libc", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int socket(int family, int type, int protocol);

    [DllImport("libc", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int bind(int socket, in Address address, int length);

    [DllImport("libc", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint recv(int socket, byte[] buffer, nuint length, int flags);

    [DllImport("libc", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int timerfd_create(int clock, int flags);

    [DllImport("libc", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int timerfd_settime(int file, int flags, in Timer value, nint old);

    [DllImport("libc", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int eventfd(uint value, int flags);

    [DllImport("libc", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int inotify_init1(int flags);

    [DllImport("libc", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int inotify_add_watch(int file, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint events);

    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int inotify_rm_watch(int file, int watch);

    [DllImport("libc", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int poll([In, Out] PollRequest[] requests, nuint count, int timeout);

    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint read(int file, byte[] buffer, nuint length);

    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint write(int file, byte[] buffer, nuint length);

    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int close(int file);

    [StructLayout(LayoutKind.Sequential)]
    private struct Address
    {
        public ushort Family;
        public ushort Padding;
        public uint Port;
        public uint Groups;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timer
    {
        public long IntervalSeconds;
        public long IntervalNanoseconds;
        public long Seconds;
        public long Nanoseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollRequest
    {
        public int File;
        public short Events;
        public short Result;
    }
}
