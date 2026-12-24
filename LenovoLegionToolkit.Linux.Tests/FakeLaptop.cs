using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LenovoLegionToolkit.Linux.Tests;

/// <summary>A sysfs tree in a temp directory that reacts to writes the way the kernel drivers document it. Numbers are made up.</summary>
public sealed class FakeLaptop : Sysfs, IDisposable
{
    public const string Profile = "sys/class/platform-profile/platform-profile-1";
    public const string Attributes = "sys/class/firmware-attributes/lenovo-wmi-other-0/attributes";
    public const string Battery = "sys/class/power_supply/BAT0";
    public const string Fans = "sys/class/hwmon/hwmon4";
    public const string ConservationMode = "sys/bus/platform/devices/VPC2004:00/conservation_mode";

    private readonly string _root;

    public string Root => _root;

    /// <summary>Successful writes, as "file=value".</summary>
    public List<string> Writes { get; } = [];

    /// <summary>Returns true to swallow a write (path, value), or throws to fail it.</summary>
    public Func<string, string, bool> Intercept { get; set; } = (_, _) => false;

    public FakeCpu? Cpu { get; set; }

    public override IMsr Msr => Cpu ?? base.Msr;

    public FakeLaptop() : this(Directory.CreateTempSubdirectory("blackbook-").FullName) { }

    /// <summary>What opening the driver library returns; null means that the library is missing.</summary>
    public FakeGpu? Gpu { get; set; } = new();

    /// <summary>Opens a tree that another process made.</summary>
    public FakeLaptop(string root) : base(root) => _root = root;

    public static FakeLaptop Full(string mode = "custom")
    {
        var laptop = new FakeLaptop();
        laptop.Put("sys/class/dmi/id/sys_vendor", "LENOVO");
        laptop.Put("sys/class/dmi/id/product_version", "Legion Pro 7 16IRX8H");
        laptop.Put("sys/class/dmi/id/product_name", "82WQ");
        laptop.Put("sys/class/dmi/id/bios_version", "KWCN00WW");
        laptop.Put("sys/class/dmi/id/bios_date", "01/01/2025");
        laptop.Put("sys/class/platform-profile/platform-profile-0/name", "other-driver");
        laptop.Put($"{Profile}/name", "lenovo-wmi-gamezone");
        laptop.Put($"{Profile}/choices", "low-power balanced performance custom");
        laptop.Put($"{Profile}/profile", mode);
        laptop.PutLimit("ppt_pl1_spl", current: 60, min: 40, max: 100, step: 5, defaultValue: 55);
        laptop.PutLimit("ppt_pl2_sppt", current: 120, min: 50, max: 160, step: 1, defaultValue: 110);
        laptop.Put($"{Battery}/type", "Battery");
        laptop.Put($"{Battery}/capacity", "79");
        laptop.Put($"{Battery}/status", "Discharging");
        laptop.Put($"{Battery}/power_now", "23450000");
        laptop.Put($"{Battery}/charge_types", "Fast [Standard] Long_Life");
        laptop.Put($"{Fans}/name", "lenovo_wmi_other");
        laptop.Put($"{Fans}/fan1_input", "2100");
        laptop.Put($"{Fans}/fan1_target", "0");
        laptop.Put($"{Fans}/fan1_min", "1700");
        laptop.Put($"{Fans}/fan1_max", "4900");
        laptop.Put($"{Fans}/fan2_input", "0");
        laptop.Put("sys/class/power_supply/ADP0/type", "Mains");
        laptop.Put("sys/class/power_supply/ADP0/online", "0");
        laptop.Put($"{FakeGpu.Device}/vendor", "0x10de");
        laptop.Put($"{FakeGpu.Device}/class", "0x030000");
        laptop.Put($"{FakeGpu.Device}/power/runtime_status", "active");
        return laptop;
    }

    /// <summary>A background service that is installed, enabled and running, as systemd shows it.</summary>
    public void PutService()
    {
        Put(ServiceState.UnitFile, "");
        Put(ServiceState.EnabledLink, "");
        Put(ServiceState.Processes, "700");
    }

    public void PutLimit(string name, int current, int min, int max, int step, int defaultValue)
    {
        Put($"{Attributes}/{name}/type", "integer");
        Put($"{Attributes}/{name}/display_name", $"Set {name}");
        Put($"{Attributes}/{name}/current_value", $"{current}");
        Put($"{Attributes}/{name}/min_value", $"{min}");
        Put($"{Attributes}/{name}/max_value", $"{max}");
        Put($"{Attributes}/{name}/scalar_increment", $"{step}");
        Put($"{Attributes}/{name}/default_value", $"{defaultValue}");
    }

    public void Put(string path, string content)
    {
        var file = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content + "\n");
    }

    /// <summary>A running process with these open files. The files are real links, as in /proc, and lead nowhere.</summary>
    public void PutProcess(int pid, string name, int uid, params string[] files)
    {
        Put($"proc/{pid}/comm", name);
        Put($"proc/{pid}/stat", $"{pid} ({name}) S 1 {pid} {pid} 0 -1 4194304 100");
        Put($"proc/{pid}/status", $"Name:\t{name}\nUid:\t{uid}\t{uid}\t{uid}\t{uid}");
        Directory.CreateDirectory(FullPath($"proc/{pid}/fd"));
        for (var i = 0; i < files.Length; i++)
            File.CreateSymbolicLink(FullPath($"proc/{pid}/fd/{i}"), files[i]);
    }

    /// <summary>Runs before the open files of a process are read; throws to refuse. File permissions do not stop root, which may run the tests.</summary>
    public Action<string> BeforeOpenFiles { get; set; } = _ => { };

    public override IReadOnlyList<string>? OpenFiles(string process)
    {
        try
        {
            BeforeOpenFiles(process);
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        return base.OpenFiles(process);
    }

    public void Remove(string path)
    {
        if (Directory.Exists(Path.Combine(_root, path)))
            Directory.Delete(Path.Combine(_root, path), true);
        else
            File.Delete(Path.Combine(_root, path));
    }

    public void MakeReadOnly(string path) => File.SetAttributes(Path.Combine(_root, path), FileAttributes.ReadOnly);

    /// <summary>Real /sys/class entries are symbolic links.</summary>
    public void MoveBehindLink(string path)
    {
        var target = Path.Combine(_root, "sys/devices", Path.GetFileName(path));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(Path.Combine(_root, path), target);
        Directory.CreateSymbolicLink(Path.Combine(_root, path), target);
    }

    public string? Limit(string name) => Read($"{Attributes}/{name}/current_value");

    public override void Write(string path, string value)
    {
        if (Intercept(path, value))
            return;

        if (path.EndsWith("/current_value") && Read($"{Profile}/profile") != "custom")
            throw new IOException("Device or resource busy");

        base.Write(path, value); // Proves the real write path, which does not truncate.
        Put(path, path.EndsWith("/charge_types")
            ? string.Join(' ', "Fast Standard Long_Life".Split(' ').Select(t => t == value ? $"[{t}]" : t))
            : value);
        Writes.Add($"{(path.EndsWith("/current_value") ? path.Split('/')[^2] : Path.GetFileName(path))}={value}");
    }

    public (int ExitCode, string Output, string Error) Run(params string[] args) => Answer("", args);

    /// <summary>Runs a command that asks for an answer; "" is a closed input.</summary>
    public (int ExitCode, string Output, string Error) Answer(string input, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        return (Program.Run(args, this, output, error, new StringReader(input), openGpu: OpenGpu, autoMode: new() { IsRoot = true }), output.ToString(), error.ToString());
    }

    public INvidiaGpu OpenGpu(string address) =>
        Gpu?.Open(address) ?? throw new GpuException("the NVIDIA driver is not installed", unsupported: true);

    public void Dispose() => Directory.Delete(_root, true);
}
