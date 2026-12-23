using System.IO;
using LenovoLegionToolkit.Tuning;
using LenovoLegionToolkit.Tuning.Tests;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

public class MeasureTests
{
    private const string Ac = "sys/class/power_supply/ADP0/online";

    [Fact]
    public void ReadsMicrowattHours()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Put($"{FakeLaptop.Battery}/energy_now", "60000000");
        laptop.Put($"{FakeLaptop.Battery}/energy_full", "99900000");
        laptop.Put($"{FakeLaptop.Battery}/power_now", "-23450000");

        Assert.Equal(new(false, 23.45, 60, 99.9), new Power(laptop).ReadDrain());
    }

    [Fact]
    public void ReadsMicroampHoursAtTheDesignVoltage()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Put($"{FakeLaptop.Battery}/charge_now", "4000000");
        laptop.Put($"{FakeLaptop.Battery}/charge_full", "6000000");
        laptop.Put($"{FakeLaptop.Battery}/voltage_now", "17000000");
        laptop.Put($"{FakeLaptop.Battery}/voltage_min_design", "15000000");

        Assert.Equal(new(false, 23.45, 60, 90), new Power(laptop).ReadDrain());
    }

    [Theory]
    [InlineData("Discharging", "0", false)]
    [InlineData("Discharging", "1", true)]
    [InlineData("Discharging", null, false)]
    [InlineData("Charging", "0", true)]
    [InlineData("Not charging", null, true)]
    [InlineData("Unknown", "0", false)]
    [InlineData("Unknown", null, null)]
    public void DetectsAc(string status, string? online, bool? expected)
    {
        using var laptop = FakeLaptop.Full();
        laptop.Put($"{FakeLaptop.Battery}/status", status);
        if (online is null)
            laptop.Remove(Ac);
        else
            laptop.Put(Ac, online);

        Assert.Equal(expected, new Power(laptop).ReadDrain().OnAc);
    }

    [Fact]
    public void NoticesAcThatIsConnectedLater()
    {
        using var laptop = FakeLaptop.Full();
        var power = new Power(laptop);
        Assert.False(power.ReadDrain().OnAc);

        laptop.Put(Ac, "1");

        Assert.True(power.ReadDrain().OnAc);
    }

    [Fact]
    public void MeasuresAndCompares()
    {
        using var laptop = FakeLaptop.Full();
        var file = Path.GetTempFileName();
        try
        {
            var output = new StringWriter();
            string[] measure = ["measure", "--minutes", "1", "--file", file, "--label", "idle"];
            Assert.Equal(0, Program.Run(measure, laptop, output, output, time: new InstantTime()));
            Assert.Equal(0, Program.Run(measure, laptop, output, output, time: new InstantTime()));

            Assert.All(BatteryRun.Load(file), run => Assert.Equal((6, 23.45), (run.Samples, double.Round(run.AverageWatts, 6))));
            Assert.Matches("6, 0 missing +6, 0 missing", laptop.Run("compare", "idle", "--file", file).Output);
            Assert.Empty(laptop.Writes);

            laptop.Put(Ac, "1");
            Assert.Equal(1, laptop.Run(measure).ExitCode);
            Assert.Equal(2, BatteryRun.Load(file).Count);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("measure")]
    [InlineData("measure", "--label")]
    [InlineData("measure", "--label", "a", "--minutes", "0")]
    [InlineData("measure", "--label", "a", "--minutes", "x")]
    [InlineData("measure", "--label", "a", "--dry-run")]
    [InlineData("compare")]
    [InlineData("compare", "a", "--file")]
    [InlineData("compare", "a", "--files", "b")]
    public void RejectsWrongUsage(params string[] args)
    {
        using var laptop = FakeLaptop.Full();

        Assert.Equal(2, laptop.Run(args).ExitCode);
    }
}
