using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace LenovoLegionToolkit.Linux;

/// <summary>Runs <see cref="Service"/> below systemd: readiness, watchdog and a clean stop.</summary>
public static class ServiceHost
{
    private static readonly TimeSpan GpuTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Returns null on wrong usage.</summary>
    public static int? Run(string[] options, Sysfs sysfs, Func<string, INvidiaGpu> openGpu, TextWriter output)
    {
        switch (options)
        {
            case []:
                ServiceState.Read(sysfs).Print(output);
                return 0;
            // The rest is for systemd and for the service itself.
            case ["run" or "gpu-check" or "gpu-load"] when Environment.GetEnvironmentVariable("NOTIFY_SOCKET") is null || !Environment.IsPrivilegedProcess:
                throw new CommandException($"Only systemd runs this; use \"sudo systemctl start {ServiceState.Unit}\".");
            case ["run"]:
                Loop(sysfs, output);
                return 0;
            case ["gpu-check"]:
                return SavedTuning.Read(sysfs)?.Gpu is { } expected && Gpu.IsActive(expected, sysfs, openGpu) ? 0 : 1;
            case ["gpu-load"]:
                Gpu.Load(SavedTuning.Read(sysfs)?.Gpu ?? throw new CommandException("No GPU tuning is saved."), sysfs, openGpu, output);
                return 0;
            default:
                return null;
        }
    }

    private static void Loop(Sysfs sysfs, TextWriter output)
    {
        using var events = new ServiceEvents(sysfs);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c =>
        {
            c.Cancel = true;
            events.Stop();
        });
        // blackbook-sleep.service sends it. The kernel's own message about waking up is missing when sleeping failed.
        using var wake = PosixSignalRegistration.Create(PosixSignal.SIGHUP, c =>
        {
            c.Cancel = true;
            events.WakeUp();
        });
        using var service = new Service(sysfs, output, command =>
        {
            var code = RunGpu(command, output);
            events.ForgetGpu();
            return code;
        });

        // First of all, because the rest of the boot waits for it. Changes from now on are noticed.
        Notify("READY=1");
        // Half of the time that systemd allows. The loop itself reports, so that a loop that hangs is noticed.
        var pause = long.TryParse(Environment.GetEnvironmentVariable("WATCHDOG_USEC"), out var microseconds) ? TimeSpan.FromMicroseconds(microseconds / 2) : TimeSpan.FromHours(1);
        service.Start();
        for (var found = ServiceEvent.None; !found.HasFlag(ServiceEvent.Stop);)
        {
            Notify("WATCHDOG=1");
            events.WatchGpu(service.WantsGpu);
            found = events.Wait(service.Due is { } due && due < pause ? due : pause);
            service.Handle(found & ~ServiceEvent.Stop);
        }

        Notify("STOPPING=1");
        service.Stop();
    }

    private static int RunGpu(string command, TextWriter output)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["service", $"gpu-{command}"]) { UseShellExecute = false })!;
            if (process.WaitForExit(GpuTimeout))
                return process.ExitCode;
            process.Kill();
            output.WriteLine("<4>The NVIDIA driver does not answer.");
        }
        catch (Win32Exception e)
        {
            output.WriteLine($"<4>The GPU could not be asked: {e.Message}");
        }

        return 1;
    }

    private static void Notify(string state)
    {
        if (sd_notify(0, state) < 0)
            throw new CommandException("systemd does not accept messages from the service.");
    }

    [DllImport("libsystemd.so.0"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sd_notify(int unset, [MarshalAs(UnmanagedType.LPUTF8Str)] string state);
}
