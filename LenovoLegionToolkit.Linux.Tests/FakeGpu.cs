using System;
using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Linux.Tests;

/// <summary>An NVIDIA GPU that behaves the way nvml.h documents it. Numbers are made up.</summary>
public sealed class FakeGpu : INvidiaGpu
{
    public const string Device = "sys/bus/pci/devices/0000:01:00.0";
    public const string RememberedCap = "run/blackbook/gpu-max-clock";

    public Dictionary<GpuClock, ClockOffset> Offsets { get; } = new()
    {
        [GpuClock.Core] = new(0, -1000, 1000),
        [GpuClock.Memory] = new(200, -2000, 6000)
    };

    public int[] Clocks { get; set; } = [210, 1680, 1695, 1710, 3105];
    public int? Cap { get; private set; }
    public int Opened { get; private set; }

    /// <summary>Attempted writes, such as "Core=150" and "cap=210-1695".</summary>
    public List<string> Writes { get; } = [];

    /// <summary>Returns true to swallow a write, or throws to fail it.</summary>
    public Func<string, bool> Intercept { get; set; } = _ => false;

    /// <summary>Thrown when an offset is read.</summary>
    public GpuException? OffsetError { get; set; }

    public string? Name => "NVIDIA GeForce RTX 4090 Laptop GPU";
    public string? DriverVersion => "580.10";
    public double? Watts => 12.345;
    public double? LimitWatts { get; set; } = 150;
    public bool MayWrite { get; set; } = true;

    public INvidiaGpu Open(string address)
    {
        if (address != "0000:01:00.0")
            throw new GpuException("wrong address");
        Opened++;
        return this;
    }

    public ClockOffset ReadOffset(GpuClock clock) => OffsetError is null ? Offsets[clock] : throw OffsetError;

    public void SetOffset(GpuClock clock, int megahertz) =>
        Write($"{clock}={megahertz}", () => Offsets[clock] = Offsets[clock] with { Current = megahertz });

    public IReadOnlyList<int> SupportedClocks() => Clocks;

    public void LockClocks(int min, int max) => Write($"cap={min}-{max}", () => Cap = max);

    public void UnlockClocks() => Write("cap=off", () => Cap = null);

    public void Dispose() { }

    private void Write(string write, Action apply)
    {
        Writes.Add(write);
        if (!Intercept(write))
            apply();
    }
}
