using System;
using System.IO;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

/// <summary>A fake laptop with the background service on it. Time only moves when a test says so.</summary>
public sealed class ServiceRig : IDisposable
{
    public const string Boot = "proc/sys/kernel/random/boot_id";

    private Service? _service;
    private StringWriter _log = new();

    public FakeLaptop Laptop { get; }
    public FakeCpu Cpu { get; } = new();
    public FakeTimeProvider Time { get; } = new();
    public string? Mode => Laptop.Read($"{FakeLaptop.Profile}/profile");
    public TimeSpan? Due => _service!.Due;

    /// <summary>What the service wrote since the last look.</summary>
    public string Log
    {
        get
        {
            var text = _log.ToString();
            _log.GetStringBuilder().Clear();
            return text;
        }
    }

    public ServiceRig(string mode = "balanced")
    {
        Laptop = FakeLaptop.Full(mode);
        Laptop.Cpu = Cpu;
        Laptop.PutService();
        Laptop.Put("proc/cpuinfo", "vendor_id\t: GenuineIntel\ncpu family\t: 6\nmodel\t\t: 183");
        Laptop.Put("proc/cmdline", "root=/dev/sda1 quiet");
        Laptop.Put("proc/uptime", "5000.00 9999.00");
        Laptop.Put("dev/nvidia0", "");
        Laptop.Put(Boot, "boot-1");
        Directory.CreateDirectory(Laptop.FullPath("var/lib/blackbook"));
        Laptop.Gpu!.SetOffset(GpuClock.Memory, 0);
        Laptop.Gpu.Writes.Clear();
    }

    public void Start()
    {
        Kill();
        _service = new(Laptop, _log, command => RunGpu(command, Laptop, Laptop.OpenGpu), Time);
        _service.Start();
    }

    /// <summary>The process is gone, without a chance to do anything.</summary>
    public void Kill()
    {
        _service?.Dispose();
        _service = null;
    }

    public void Stop()
    {
        _service!.Stop();
        Kill();
    }

    /// <summary>A new boot: /run is empty and the hardware has forgotten all tuning. The firmware may keep the mode.</summary>
    /// <param name="clean">False after a freeze that ended with the power button.</param>
    public void Reboot(bool clean = true, string mode = "balanced")
    {
        if (clean && _service is not null)
            Stop();
        Kill();
        if (Laptop.DirectoryExists("run/blackbook"))
            Laptop.Remove("run/blackbook");
        Laptop.Put(Boot, Guid.NewGuid().ToString());
        ForgetTuning();
        Laptop.Put($"{FakeLaptop.Profile}/profile", mode);
        Start();
    }

    public void ForgetTuning()
    {
        Cpu.Put(0, 0);
        Cpu.Put(2, 0);
        Laptop.Gpu!.SetOffset(GpuClock.Core, 0);
        Laptop.Gpu.SetOffset(GpuClock.Memory, 0);
        Laptop.Gpu.UnlockClocks();
        Laptop.Gpu.Writes.Clear();
        PutLimits(60, 120);
        Laptop.Writes.Clear();
        Cpu.Writes.Clear();
    }

    public void PutLimits(int first, int second)
    {
        Laptop.Put($"{FakeLaptop.Attributes}/ppt_pl1_spl/current_value", $"{first}");
        Laptop.Put($"{FakeLaptop.Attributes}/ppt_pl2_sppt/current_value", $"{second}");
    }

    /// <summary>One event, and then everything that the service still has to do.</summary>
    public void Send(ServiceEvent found)
    {
        Handle(found);
        for (var i = 0; _service!.Due is { } due; i++)
        {
            Assert.True(i < 100, "The service is never done.");
            Time.Advance(due);
            _service.Handle(ServiceEvent.None);
        }
    }

    public void Handle(ServiceEvent found) => _service!.Handle(found);

    /// <summary>The user or a program changes the mode without the command line tool.</summary>
    public void Choose(string mode)
    {
        Laptop.Put($"{FakeLaptop.Profile}/profile", mode);
        Send(ServiceEvent.Mode);
    }

    public void Plug(bool connected, bool tell = true)
    {
        Laptop.Put("sys/class/power_supply/ADP0/online", connected ? "1" : "0");
        Laptop.Put($"{FakeLaptop.Battery}/status", connected ? "Charging" : "Discharging");
        if (tell)
            Send(ServiceEvent.Power);
    }

    public void Sleep(bool forgets = true)
    {
        // What blackbook-sleep.service does.
        Laptop.Remove(SavedTuningGuard.Active);
        Laptop.Remove(SavedTuningGuard.Marker);
        if (forgets)
            ForgetTuning();
        Send(ServiceEvent.Wake);
    }

    /// <summary>A command, whose changes the service notices if it runs.</summary>
    public string Run(params string[] args) => Answer("keep\n", 0, args);

    public string Answer(string input, int exitCode, params string[] args)
    {
        var (code, output, error) = Laptop.Answer(input, args);
        Assert.True(code == exitCode, $"{code}: {output}{error}");
        if (_service is not null)
            Send(ServiceEvent.Settings | ServiceEvent.Mode | ServiceEvent.Gpu);
        return output + error;
    }

    public static int RunGpu(string command, FakeLaptop laptop, Func<string, INvidiaGpu> open)
    {
        try
        {
            var tuning = SavedTuning.Read(laptop)!.Gpu!;
            if (command == "check")
                return Gpu.IsActive(tuning, laptop, open) ? 0 : 1;
            Gpu.Load(tuning, laptop, open, TextWriter.Null);
            return 0;
        }
        catch (CommandException)
        {
            return 1;
        }
    }

    public void Dispose()
    {
        Kill();
        Laptop.Dispose();
    }
}
