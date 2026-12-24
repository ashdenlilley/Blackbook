using System;
using System.IO;
using System.Linq;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

public class DoctorTests
{
    private const string Kernel = "7.0.0-14-generic";

    [Fact]
    public void PassesWhenTheCoreFeaturesWork()
    {
        using var laptop = Laptop();

        var output = new StringWriter();
        Assert.Equal(0, Doctor.Run(laptop, output, _ => true));

        Assert.Matches(@"(?m)^ok +Kernel +Linux 7\.0", output.ToString());
        Assert.Contains("can be used", output.ToString());
        Assert.Empty(laptop.Writes);
    }

    [Fact]
    public void FailsWithoutTheDrivers()
    {
        using var laptop = new FakeLaptop();

        Assert.Equal(1, laptop.Run("doctor").ExitCode);
    }

    [Theory]
    [InlineData("6.16.9-arch1", CheckState.Missing, "too old")]
    [InlineData("6.17.0-5-generic", CheckState.Ok, "6.19 or newer is better")]
    [InlineData("6.19.2", CheckState.Ok, "new enough")]
    [InlineData("7.3.0-1-generic", CheckState.Ok, "new enough")]
    [InlineData("custom", CheckState.Missing, "cannot be read")]
    public void ChecksTheKernelVersion(string release, CheckState state, string advice)
    {
        using var laptop = Laptop();
        laptop.Put("proc/sys/kernel/osrelease", release);

        Expect(laptop, "Kernel", state, advice);
    }

    [Theory]
    [InlineData("modules.dep", "kernel/drivers/platform/x86/lenovo/lenovo-wmi-gamezone.ko.zst: kernel/drivers/platform/x86/lenovo/wmi-helpers.ko.zst", "sudo modprobe lenovo_wmi_gamezone")]
    [InlineData("modules.builtin", "kernel/drivers/platform/x86/lenovo/lenovo-wmi-gamezone.ko", "offers nothing on this laptop")]
    [InlineData("modules.dep", "kernel/other.ko: kernel/drivers/platform/x86/lenovo/lenovo-wmi-gamezone.ko", "CONFIG_LENOVO_WMI_GAMEZONE")]
    public void SaysWhyADriverDoesNotWork(string list, string content, string advice)
    {
        using var laptop = Laptop();
        laptop.Remove(FakeLaptop.Profile);
        laptop.Put($"lib/modules/{Kernel}/{list}", content);

        Expect(laptop, "Power modes", CheckState.Missing, advice);
        Assert.False(Doctor.CoreWorks(Doctor.Read(laptop, _ => true)));
    }

    [Fact]
    public void ALoadedDriverThatOffersNothingIsNotEnough()
    {
        using var laptop = Laptop();
        laptop.Remove(FakeLaptop.Attributes);
        laptop.Put("sys/module/lenovo_wmi_other/refcnt", "0");

        Expect(laptop, "Power limits", CheckState.Missing, "offers nothing on this laptop");
    }

    [Theory]
    [InlineData("nouveau", true, CheckState.Missing, "nouveau driver is in use")]
    [InlineData("nvidia", true, CheckState.Ok, "Version 595.58")]
    [InlineData("nvidia", false, CheckState.Missing, "libnvidia-ml.so.1")]
    [InlineData("other", true, CheckState.Missing, "Install NVIDIA's own driver")]
    public void ChecksTheNvidiaDriver(string module, bool library, CheckState state, string advice)
    {
        using var laptop = Laptop();
        laptop.Put("sys/bus/pci/devices/0000:01:00.0/vendor", "0x10de");
        laptop.Put($"sys/module/{module}/version", "595.58");

        Expect(laptop, "NVIDIA driver", state, advice, library);
    }

    [Fact]
    public void NeedsNoNvidiaDriverWithoutTheGpu()
    {
        using var laptop = Laptop();
        laptop.Remove(FakeGpu.Device);

        Expect(laptop, "NVIDIA driver", CheckState.NotNeeded, "No NVIDIA GPU");
    }

    [Theory]
    [InlineData("[none] integrity confidentiality", "\u0006\0\0\0\u0001", CheckState.Ok, "off")]
    [InlineData("none [integrity] confidentiality", "\u0006\0\0\0\u0001", CheckState.Missing, "Secure Boot")]
    [InlineData("none [integrity] confidentiality", "\u0006\0\0\0\0", CheckState.Missing, "kernel command line")]
    [InlineData(null, "\u0006\0\0\0\u0001", CheckState.Missing, "Secure Boot is on")]
    [InlineData(null, "\u0006\0\0\0\0", CheckState.Ok, "no lockdown")]
    [InlineData(null, null, CheckState.Ok, "no lockdown")]
    public void ChecksLockdownAndSecureBoot(string? lockdown, string? secureBoot, CheckState state, string advice)
    {
        using var laptop = Laptop();
        if (lockdown is not null)
            laptop.Put("sys/kernel/security/lockdown", lockdown);
        if (secureBoot is not null)
        {
            var variable = Path.Combine(laptop.Root, "sys/firmware/efi/efivars/SecureBoot-8be4df61-93ca-11d2-aa0d-00e098032b8c");
            Directory.CreateDirectory(Path.GetDirectoryName(variable)!);
            File.WriteAllText(variable, secureBoot);
        }

        Expect(laptop, "Kernel lockdown", state, advice);
    }

    [Fact]
    public void ChecksTheOptionalParts()
    {
        using var laptop = Laptop();
        Expect(laptop, "pkexec", CheckState.Missing, "apt install pkexec");
        Expect(laptop, "CPU registers (msr)", CheckState.Missing, "CONFIG_X86_MSR");
        Expect(laptop, "Other power tools", CheckState.NotNeeded, "Neither");
        Assert.True(Doctor.CoreWorks(Doctor.Read(laptop, _ => true)));

        laptop.Put("usr/bin/pkexec", "");
        laptop.Put($"lib/modules/{Kernel}/modules.dep", "kernel/arch/x86/kernel/msr.ko.zst:");
        laptop.Put("proc/812/comm", "power-profiles-");
        laptop.Put("proc/813/comm", "tuned");
        Expect(laptop, "pkexec", CheckState.Ok, "password");
        Expect(laptop, "CPU registers (msr)", CheckState.Missing, "sudo modprobe msr");
        Expect(laptop, "Other power tools", CheckState.Ok, "power-profiles-daemon and TuneD");

        laptop.Put("dev/cpu/0/msr", "");
        Expect(laptop, "CPU registers (msr)", CheckState.Ok, "loaded");
    }

    [Theory]
    [InlineData("mode", "balanced")]
    [InlineData("limits", "ppt_pl1_spl=80")]
    [InlineData("gpu", "core=100")]
    [InlineData("cpu-voltage", "-50")]
    [InlineData("mode-while", "performance")]
    public void PkexecMayRunTheCommandsThatNeedRoot(params string[] args) => Assert.Null(Elevation.Refusal(args, "1000"));

    [Theory]
    [InlineData("measure", "--label", "a", "--file", "/etc/profile.d/a.sh")]
    [InlineData("compare", "a", "--file", "/etc/shadow")]
    [InlineData("--dry-run", "measure")]
    [InlineData("run", "--", "id")]
    [InlineData("mode-while", "performance", "extra")]
    [InlineData]
    public void PkexecMayRunNothingElse(params string[] args)
    {
        Assert.NotNull(Elevation.Refusal(args, "1000"));
        Assert.Null(Elevation.Refusal(args, null));
    }

    private static FakeLaptop Laptop()
    {
        var laptop = FakeLaptop.Full();
        laptop.Put("proc/sys/kernel/osrelease", Kernel);
        return laptop;
    }

    private static void Expect(FakeLaptop laptop, string name, CheckState state, string advice, bool library = true)
    {
        var check = Doctor.Read(laptop, _ => library).Single(c => c.Name == name);
        Assert.Equal(state, check.State);
        Assert.Contains(advice, check.Advice, StringComparison.Ordinal);
    }
}
