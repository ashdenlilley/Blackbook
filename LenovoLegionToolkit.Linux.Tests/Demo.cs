using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Styling;
using LenovoLegionToolkit.Linux.App;

namespace LenovoLegionToolkit.Linux.Tests;

/// <summary>
/// The real window over a fake laptop, for screenshots and for trying it without the hardware. It lives here so that the
/// released window has no switch that points it elsewhere.
/// "dotnet run -- demo [dark|light] [page number] [laptop|unsupported]"; "tool" is the fake "blackbook" that the demo and the tests start.
/// </summary>
public static class Demo
{
    public static int Main(string[] args)
    {
        switch (args)
        {
            case ["tool", var root, .. var command]:
                return Tool(new(root), command);
            case ["demo", .. var options]:
                using (var laptop = options.Contains("unsupported") ? new FakeLaptop() : Laptop())
                {
                    var page = options.Select(o => int.TryParse(o, out var number) ? number : 0).DefaultIfEmpty().Max();
                    return AppBuilder.Configure(() => new App.App(() => new(new FakeBackend(laptop)) { PageIndex = page })
                        {
                            RequestedThemeVariant = options.Contains("light") ? ThemeVariant.Light : ThemeVariant.Dark
                        })
                        .UseX11().UseSkia().UseHarfBuzz()
                        .StartWithClassicDesktopLifetime([]);
                }
            default:
                Console.Error.WriteLine("Use \"demo\", or run the tests with \"dotnet test\".");
                return 2;
        }
    }

    public static FakeLaptop Laptop()
    {
        var laptop = FakeLaptop.Full();
        laptop.Put("proc/sys/kernel/osrelease", "7.0.0-14-generic");
        laptop.Put("sys/module/nvidia/version", "595.58");
        laptop.Put("sys/kernel/security/lockdown", "[none] integrity confidentiality");
        laptop.Put("lib/modules/7.0.0-14-generic/modules.dep", "kernel/arch/x86/kernel/msr.ko.zst:");
        laptop.Put("usr/bin/pkexec", "");
        laptop.Put("proc/812/comm", "power-profiles-");
        FakePlasma.Install(laptop);
        laptop.PutProcess(1, "systemd", 0);
        laptop.PutProcess(2310, "gnome-shell", 1000, "/dev/dri/card1", "/dev/dri/renderD129");
        laptop.PutProcess(5127, "python3", 1000, "/dev/nvidiactl", "/dev/nvidia0", "/dev/nvidia0", "/dev/nvidia-uvm");
        laptop.Put($"{FakeGpu.Device}/drm/card1/dev", "226:1");
        laptop.Put($"{FakeGpu.Device}/drm/renderD129/dev", "226:129");
        laptop.Put($"{FakeGpu.Device}/power/control", "auto");
        laptop.Put("etc/passwd", "root:x:0:0:root:/root:/bin/bash\nstudent:x:1000:1000::/home/student:/bin/bash");
        laptop.Put("gpu", "core=0");
        laptop.PutService();
        laptop.Put("proc/cpuinfo", "processor\t: 0\nvendor_id\t: GenuineIntel\ncpu family\t: 6\nmodel\t\t: 183\nmodel name\t: 13th Gen Intel(R) Core(TM) i9-13900HX");
        return laptop;
    }

    private static int Tool(FakeLaptop laptop, string[] args)
    {
        var gpu = new FakeGpu { Clocks = [.. Enumerable.Range(14, 194).Select(n => n * 15)] };
        gpu.Offsets[GpuClock.Core] = gpu.Offsets[GpuClock.Core] with { Current = int.Parse((laptop.Read("gpu") ?? "core=0").Split('=')[1]) };
        // Other processes read the offset while a trial runs.
        gpu.Intercept = write =>
        {
            if (write.StartsWith("Core="))
                laptop.Put("gpu", write.ToLowerInvariant());
            return false;
        };

        laptop.Cpu = new();
        laptop.Cpu.Put(0, -31);
        laptop.Cpu.Put(2, -31);

        // Other processes read the mode meanwhile, and the kernel never shows them half of a write.
        laptop.Intercept = (path, value) =>
        {
            if (path != $"{FakeLaptop.Profile}/profile")
                return false;
            laptop.Put("profile.new", value);
            File.Move(laptop.FullPath("profile.new"), laptop.FullPath(path), true);
            return true;
        };
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        if (args is not ["auto" or "tuning", ..])
            return Run();

        // The background service, for as long as the command takes.
        laptop.Put("dev/nvidia0", "");
        using var service = new Service(laptop, TextWriter.Null, command => ServiceRig.RunGpu(command, laptop, gpu.Open));
        service.Start();
        var command = Task.Run(Run);
        while (!command.Wait(20))
        {
            if (laptop.Exists(TuningState.LoadRequest))
                service.Handle(ServiceEvent.Load);
        }

        service.Handle(ServiceEvent.Settings);
        return command.Result;

        int Run() => Program.Run(args, laptop, Console.Out, Console.Error, Console.In, openGpu: gpu.Open, stop: stop.Token, modeRun: ModeRun(laptop), autoMode: AutoMode(), vrr: new FakePlasma(laptop).Vrr);
    }

    private static AutoMode AutoMode() => new() { IsRoot = true };

    /// <summary>"run" with a helper that is a real process, but gets no root rights.</summary>
    public static ModeRun ModeRun(FakeLaptop laptop) => new()
    {
        IsRoot = false,
        Elevate = args => new("dotnet", [typeof(Demo).Assembly.Location, "tool", laptop.Root, .. args])
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        }
    };
}

public sealed class FakeBackend(FakeLaptop laptop) : Backend(laptop)
{
    /// <summary>The commands that the window ran.</summary>
    public List<string> Commands { get; } = [];

    public FakeLaptop Laptop => laptop;

    public override string? ChangesUnavailable => null;

    public void ChangeMode(string mode) => laptop.Put($"{FakeLaptop.Profile}/profile", mode);

    /// <summary>How often the window read the status.</summary>
    public int Reads => _reads;

    private int _reads;

    public override Status ReadStatus()
    {
        Interlocked.Increment(ref _reads);
        return base.ReadStatus();
    }

    public override IReadOnlyList<Check> ReadChecks() => Doctor.Read(laptop, _ => true);

    public override CommandRun ReadFullStatus() => CommandRun.Start(Tool(["status", "--json"]), isTrial: false);

    public override VrrReading ReadVrr() => new FakePlasma(laptop).Vrr.Read(laptop);

    public override CommandRun ChangeAsUser(IReadOnlyList<string> args)
    {
        Commands.Add($"as user: {string.Join(' ', args)}");
        return CommandRun.Start(Tool(args), isTrial: false);
    }

    public override CommandRun Change(IReadOnlyList<string> args, bool isTrial)
    {
        Commands.Add(string.Join(' ', args));
        return CommandRun.Start(Tool(args), isTrial);
    }

    /// <summary>A real process, so that real pipes carry the conversation.</summary>
    public ProcessStartInfo Tool(IReadOnlyList<string> args)
    {
        var info = Elevated.Change(args);
        info.FileName = "dotnet";
        info.ArgumentList.RemoveAt(0);
        info.ArgumentList.Insert(0, laptop.Root);
        info.ArgumentList.Insert(0, "tool");
        info.ArgumentList.Insert(0, typeof(Demo).Assembly.Location);
        info.WorkingDirectory = Path.GetTempPath();
        return info;
    }
}
