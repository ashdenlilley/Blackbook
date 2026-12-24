using System;
using LenovoLegionToolkit.Linux.App;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

public sealed class StatusJsonTests : IDisposable
{
    private readonly FakeLaptop _laptop = FakeLaptop.Full();

    public void Dispose() => _laptop.Dispose();

    [Fact]
    public void ReadsTheGpuAsTheToolReportsIt()
    {
        var gpu = StatusJson.Gpu(_laptop.Run("status", "--json").Output);

        Assert.Equal("NVIDIA GeForce RTX 4090 Laptop GPU", gpu.Name);
        Assert.Equal(new(0, -1000, 1000), gpu.Core);
        Assert.Equal(new(200, -2000, 6000), gpu.Memory);
        // The list of the fake is uneven, so no step may be claimed.
        Assert.Equal(new(null, 210, 3105), gpu.MaxClock);
        Assert.Null(gpu.Reason);
    }

    [Fact]
    public void OffersOnlyClocksOfAnEvenList()
    {
        _laptop.Gpu!.Clocks = [210, 225, 240];
        Assert.Equal(15, StatusJson.Gpu(_laptop.Run("status", "--json").Output).MaxClock!.Step);
    }

    [Fact]
    public void SaysHowToReadASleepingGpu()
    {
        _laptop.Put($"{FakeGpu.Device}/power/runtime_status", "suspended");
        var gpu = StatusJson.Gpu(_laptop.Run("status", "--json").Output);

        Assert.Null(gpu.Core);
        Assert.Contains("Asleep", gpu.Reason);
        Assert.Contains("Start a program", gpu.Reason);
    }

    [Fact]
    public void SaysWhyTheGpuIsMissing()
    {
        _laptop.Gpu = null;
        Assert.Contains("driver is not installed", StatusJson.Gpu(_laptop.Run("status", "--json").Output).Reason);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    public void RefusesAnythingElse(string json)
    {
        Assert.NotNull(StatusJson.Gpu(json).Reason);
        Assert.NotNull(StatusJson.Voltage(json).Reason);
        Assert.Null(StatusJson.Voltage(json).Offset);
    }

    [Theory]
    [InlineData(-30, -30, -30, -60)]
    [InlineData(-90, -80, -80, -100)]
    public void OffersTheNextVoltageStep(int core, int cache, int now, int lowest) =>
        Assert.Equal(new(now, lowest, 0), StatusJson.Voltage(Voltage(core, cache, "")).Offset);

    [Fact]
    public void SaysWhyTheVoltageCannotChange()
    {
        var voltage = StatusJson.Voltage(Voltage(0, 0, "\"locked by the BIOS\""));
        Assert.Null(voltage.Offset);
        Assert.Equal("locked by the BIOS", voltage.Reason);
    }

    private static string Voltage(int core, int cache, string problems) =>
        $$"""{ "coreMillivolts": {{core}}, "cacheMillivolts": {{cache}}, "lowestMillivolts": -100, "maxStepMillivolts": 30, "problems": [{{problems}}] }""";
}
