using System.Text.Json;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

public class StatusTests
{
    [Fact]
    public void ShowsEverythingTheKernelReports()
    {
        using var laptop = FakeLaptop.Full();
        laptop.MoveBehindLink(FakeLaptop.Profile);
        laptop.MoveBehindLink(FakeLaptop.Battery);

        var (exitCode, output, _) = laptop.Run("status");

        Assert.Equal(0, exitCode);
        Assert.Contains("LENOVO Legion Pro 7 16IRX8H (82WQ)", output);
        Assert.Contains("KWCN00WW (01/01/2025)", output);
        Assert.Contains("custom (choices: low-power, balanced, performance, custom)", output);
        Assert.Contains("60 (min 40, max 100, step 5, default 55)", output);
        Assert.Contains("Standard (choices: Fast, Standard, Long_Life), conservation off", output);
        Assert.Contains("79%, Discharging, 23.5 W", output);
        Assert.Contains("not connected", output);
        Assert.DoesNotContain("not exposed", output);
    }

    [Fact]
    public void JsonCarriesTheSameValues()
    {
        using var laptop = FakeLaptop.Full();

        using var json = JsonDocument.Parse(laptop.Run("status", "--json").Output);

        Assert.Equal("custom", json.RootElement.GetProperty("powerMode").GetString());
        Assert.Equal(100, json.RootElement.GetProperty("powerLimits")[0].GetProperty("max").GetInt32());
        Assert.False(json.RootElement.GetProperty("conservation").GetBoolean());
        Assert.False(json.RootElement.GetProperty("acOnline").GetBoolean());
        Assert.Empty(json.RootElement.GetProperty("unavailable").EnumerateObject());
    }

    [Fact]
    public void SaysWhatIsMissingInsteadOfInventingIt()
    {
        using var laptop = new FakeLaptop();

        var (exitCode, output, _) = laptop.Run("status");
        using var json = JsonDocument.Parse(laptop.Run("status", "--json").Output);

        Assert.Equal(0, exitCode);
        Assert.Contains("lenovo-wmi-gamezone driver, Linux 6.17", output);
        Assert.Contains("lenovo-wmi-other driver, Linux 6.17", output);
        Assert.Contains("ideapad_laptop driver", output);
        Assert.Contains("no battery reported", output);
        Assert.Contains("no AC adapter reported", output);
        foreach (var name in new[] { "vendor", "powerMode", "chargeType", "conservation", "battery", "acOnline" })
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty(name).ValueKind);
    }

    [Fact]
    public void ReportsUnreadableValuesAsUnknown()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Remove($"{FakeLaptop.Attributes}/ppt_pl1_spl/current_value");
        laptop.Remove($"{FakeLaptop.Attributes}/ppt_pl1_spl/max_value");

        Assert.Contains("unknown (min unknown, max unknown, step unknown, default 55)", laptop.Run("status").Output);
    }

    [Fact]
    public void ComputesPowerFromCurrentAndVoltage()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Remove($"{FakeLaptop.Battery}/power_now");
        Assert.Contains("power draw not reported", laptop.Run("status").Output);

        laptop.Put($"{FakeLaptop.Battery}/current_now", "2000000");
        laptop.Put($"{FakeLaptop.Battery}/voltage_now", "15500000");
        Assert.Contains("31.0 W", laptop.Run("status").Output);
    }

    [Fact]
    public void IgnoresPeripheralBatteries()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Put("sys/class/power_supply/AMOUSE/type", "Battery");
        laptop.Put("sys/class/power_supply/AMOUSE/scope", "Device");

        Assert.Equal("BAT0", new Power(laptop).BatteryName);
    }

    [Fact]
    public void ShowsFansWithoutInventingValues()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Put("sys/class/hwmon/hwmon1/name", "nvme");
        laptop.Put("sys/class/hwmon/hwmon1/fan1_input", "9999");

        var (exitCode, output, _) = laptop.Run("status");

        Assert.Equal(0, exitCode);
        Assert.Contains("2100 rpm (automatic, min 1700, max 4900)", output);
        Assert.Contains("0 rpm (no manual control, min unknown, max unknown)", output);
        Assert.DoesNotContain("9999", output);
    }

    [Fact]
    public void SaysWhyFansAreMissing()
    {
        using var laptop = FakeLaptop.Full();
        laptop.Remove(FakeLaptop.Fans);

        Assert.Contains(Fan.Unavailable, laptop.Run("status").Output);
    }
}
