using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

public sealed class CpuVoltageTests : IDisposable
{
    private const string Lockdown = "sys/kernel/security/lockdown";
    private const string AllowWrites = "sys/module/msr/parameters/allow_writes";

    private readonly FakeCpu _cpu = new();
    private readonly FakeLaptop _laptop = FakeLaptop.Full();

    public CpuVoltageTests()
    {
        _laptop.Cpu = _cpu;
        PutCpuInfo("GenuineIntel", 6, 183);
        _laptop.Put(Lockdown, "[none] integrity confidentiality");
        _laptop.Put(AllowWrites, "default");
    }

    public void Dispose() => _laptop.Dispose();

    [Fact]
    public void KeepsTheOffsetOnCoreAndCache()
    {
        var (exitCode, output, _) = _laptop.Answer("keep\n", "cpu-voltage", "-30");

        Assert.Equal(0, exitCode);
        Assert.Contains("Setting core: 0 mV -> -30 mV", output);
        Assert.Contains("A restart clears it", output);
        Assert.Equal(["0=-31", "2=-31"], _cpu.Writes);
    }

    [Fact]
    public void SendsTheCommandsThatOtherToolsSend()
    {
        PutBoth(-31);

        _laptop.Answer("keep\n", "cpu-voltage", "-50");

        // The payload is the documented example of the "undervolt" package for -50 mV.
        Assert.Contains(0x80000011F9A00000, _cpu.Commands);
        Assert.Contains(0x80000211F9A00000, _cpu.Commands);
        Assert.Contains(0x8000001000000000, _cpu.Commands);
        Assert.Contains(0x8000021000000000, _cpu.Commands);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no\n")]
    public void UndoRestoresEachPlaneExactly(string answer)
    {
        _cpu.Put(0, -10, lowBits: 0x37);
        _cpu.Put(2, -5);

        var (exitCode, output, _) = _laptop.Answer(answer, "cpu-voltage", "-20");

        Assert.Equal(1, exitCode);
        Assert.Contains("Undone", output);
        Assert.Equal(["0=-20", "2=-20", "2=-5", "0=-10"], _cpu.Writes);
        Assert.Contains(0x80000011FD800037, _cpu.Commands);
        Assert.Equal(-10 * 2097152 + 0x37, _cpu.Raw(0));
    }

    [Fact]
    public void SaysWhenTheUndoDoesNotWork()
    {
        _cpu.Intercept = (plane, offset) => plane == 0 && offset == 0;

        var (exitCode, _, error) = _laptop.Answer("", "cpu-voltage", "-30");

        Assert.Equal(1, exitCode);
        Assert.Contains("COULD NOT RESTORE core (was 0 mV, now -30 mV)", error);
        Assert.Equal(0, _cpu.Offset(2));
    }

    [Fact]
    public void AWriteThatDoesNotStickIsALock()
    {
        _cpu.Intercept = (_, _) => true;

        var (exitCode, output, error) = _laptop.Answer("keep\n", "cpu-voltage", "-30");

        Assert.Equal(1, exitCode);
        Assert.Contains("probably locked", error);
        Assert.Contains("reads back as 0 mV instead of -30 mV", error);
        Assert.Contains("were restored", error);
        Assert.DoesNotContain("Kept", output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFailingSecondPlaneRestoresTheFirst(bool throws)
    {
        _cpu.Put(0, -7);
        _cpu.Put(2, -3);
        _cpu.Intercept = (plane, offset) => plane == 2 && offset != -3 && (throws ? throw new IOException("Input/output error") : true);

        var (exitCode, _, error) = _laptop.Answer("keep\n", "cpu-voltage", "-30");

        Assert.Equal(1, exitCode);
        Assert.Contains("for the cache", error);
        Assert.Contains("were restored", error);
        Assert.Equal((-7, -3), (_cpu.Offset(0), _cpu.Offset(2)));
        Assert.Contains("0=-31", _cpu.Writes);
    }

    [Theory]
    [InlineData("-31", 0, 0, "more than 30 mV below the current core offset of 0 mV")]
    [InlineData("-60", -31, 0, "more than 30 mV below the current cache offset of 0 mV")]
    [InlineData("-101", -92, -92, "below the limit of -100 mV")]
    [InlineData("1", 0, 0, "Only negative")]
    public void RefusesUnsafeOffsets(string offset, int core, int cache, string reason)
    {
        _cpu.Put(0, core);
        _cpu.Put(2, cache);

        var (exitCode, _, error) = _laptop.Answer("keep\n", "cpu-voltage", offset);

        Assert.Equal(1, exitCode);
        Assert.Contains(reason, error);
        Assert.Contains("Nothing was changed", error);
        Assert.Empty(_cpu.Writes);
    }

    [Fact]
    public void ReachesTheLimitInFullSteps()
    {
        foreach (var offset in new[] { "-30", "-60", "-90", "-100" })
            Assert.Equal(0, _laptop.Answer("keep\n", "cpu-voltage", offset).ExitCode);

        Assert.Equal((-102, -102), (_cpu.Offset(0), _cpu.Offset(2)));
    }

    [Fact]
    public void ResetNeedsNoAnswer()
    {
        PutBoth(-82);

        var (exitCode, output, _) = _laptop.Run("cpu-voltage", "reset");

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("keep", output);
        Assert.Equal(["0=0", "2=0"], _cpu.Writes);
        Assert.Contains("Already set", _laptop.Run("cpu-voltage", "reset").Output);
    }

    [Fact]
    public void ResetThatLowersTheVoltageIsATrial()
    {
        PutBoth(20);

        Assert.Equal(1, _laptop.Run("cpu-voltage", "reset").ExitCode);

        Assert.Equal((20, 20), (_cpu.Offset(0), _cpu.Offset(2)));
    }

    [Fact]
    public void DryRunShowsTheChangeOnly()
    {
        var (exitCode, output, _) = _laptop.Run("cpu-voltage", "-30", "--dry-run");

        Assert.Equal(0, exitCode);
        Assert.Contains("Would set cache: 0 mV -> -30 mV", output);
        Assert.Empty(_cpu.Writes);
    }

    [Theory]
    [InlineData(0x194, 1ul << 20, "overclocking lock")]
    [InlineData(0x195, 1ul << 1, "Undervolt protection is on")]
    public void RefusesWhenTheBiosLocksTheVoltage(uint register, ulong value, string reason)
    {
        _cpu.Registers[register] = value;

        AssertRefused(reason);
        Assert.Empty(_cpu.Writes);
    }

    [Theory]
    [InlineData(Lockdown, "none [integrity] confidentiality", "Kernel lockdown (integrity)")]
    [InlineData(Lockdown, "none integrity [confidentiality]", "Secure Boot")]
    [InlineData(AllowWrites, "off", "msr.allow_writes=off")]
    public void RefusesWhenTheKernelBlocksWrites(string path, string content, string reason)
    {
        _laptop.Put(path, content);

        AssertRefused(reason);
        Assert.Empty(_cpu.Commands);
    }

    [Theory]
    [InlineData("AuthenticAMD", 6, 183)]
    [InlineData("GenuineIntel", 6, 186)]
    [InlineData("GenuineIntel", 15, 183)]
    public void NeverTouchesAnotherCpu(string vendor, int family, int model)
    {
        PutCpuInfo(vendor, family, model);
        _cpu.Failure = new InvalidOperationException("touched");

        AssertRefused("only works on the Core i9-13900HX");
        Assert.Empty(_cpu.Commands);
    }

    [Fact]
    public void SaysHowToLoadTheModule()
    {
        _cpu.Exists = false;

        AssertRefused("sudo modprobe msr");
        Assert.Empty(_cpu.Commands);
    }

    [Fact]
    public void RefusesAFixedVoltage()
    {
        _cpu.Put(0, 0, lowBits: 1 << 20);

        AssertRefused("fixed CPU voltage");
        Assert.Empty(_cpu.Writes);
    }

    [Fact]
    public void RefusesWhenTheOffsetsCannotBeRead()
    {
        _cpu.ErrorCode = 7;

        AssertRefused("error 0x07");
        Assert.Empty(_cpu.Writes);
    }

    [Fact]
    public void NeedsPermission()
    {
        _cpu.Failure = new UnauthorizedAccessException();

        var (exitCode, _, error) = _laptop.Run("cpu-voltage");

        Assert.Equal(1, exitCode);
        Assert.Contains(Environment.IsPrivilegedProcess ? "does not allow" : "sudo", error);
    }

    [Fact]
    public void JsonShowsTheState()
    {
        PutBoth(-31);

        using var json = JsonDocument.Parse(_laptop.Run("cpu-voltage", "--json").Output);
        var state = json.RootElement;

        Assert.Equal(-30, state.GetProperty("coreMillivolts").GetInt32());
        Assert.Equal(-30, state.GetProperty("cacheMillivolts").GetInt32());
        Assert.False(state.GetProperty("overclockingLock").GetBoolean());
        Assert.False(state.GetProperty("undervoltProtection").GetBoolean());
        Assert.Equal("none", state.GetProperty("kernelLockdown").GetString());
        Assert.Equal("default", state.GetProperty("registerWrites").GetString());
        Assert.Equal(-100, state.GetProperty("lowestMillivolts").GetInt32());
        Assert.Equal(30, state.GetProperty("maxStepMillivolts").GetInt32());
        Assert.Empty(state.GetProperty("problems").EnumerateArray());
    }

    [Fact]
    public void WhatCannotBeReadIsUnknown()
    {
        _cpu.Registers.Remove(0x194);
        _cpu.Registers[0x10A] = 0;
        _laptop.Remove(Lockdown);
        _laptop.Remove(AllowWrites);

        using var json = JsonDocument.Parse(_laptop.Run("cpu-voltage", "--json").Output);

        foreach (var name in new[] { "overclockingLock", "undervoltProtection", "kernelLockdown", "registerWrites" })
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty(name).ValueKind);
        Assert.Equal(4, _laptop.Run("cpu-voltage").Output.Split('\n').Count(l => l.TrimEnd().EndsWith(" unknown")));
    }

    [Theory]
    [InlineData("low")]
    [InlineData("-30.5")]
    [InlineData("-30", "--json")]
    public void RejectsOtherArguments(params string[] options) =>
        Assert.Equal(2, _laptop.Run(["cpu-voltage", .. options]).ExitCode);

    [Fact]
    public void ReadsAndWritesARegisterAtItsOffset()
    {
        _laptop.Cpu = null;
        Assert.False(_laptop.Msr.Exists);
        _laptop.Put("dev/cpu/0/msr", new string('.', 0x200));

        _laptop.Msr.Write(0x150, 0x80000011F9A00000);

        Assert.Equal(0x80000011F9A00000, _laptop.Msr.Read(0x150));
        Assert.Equal(new string('.', 0x150) + "\0\0", _laptop.Read("dev/cpu/0/msr")![..0x152]);
        Assert.Throws<IOException>(() => _laptop.Msr.Read(0x1000));
    }

    private void AssertRefused(string reason)
    {
        var (exitCode, _, error) = _laptop.Answer("keep\n", "cpu-voltage", "-30");
        Assert.Equal(1, exitCode);
        Assert.Contains(reason, error);
        Assert.Contains("Nothing was changed", error);

        var (stateExitCode, output, _) = _laptop.Run("cpu-voltage");
        Assert.Equal(0, stateExitCode);
        Assert.Contains(reason, output);
        Assert.DoesNotContain("No lock found", output);
    }

    private void PutBoth(int offset)
    {
        _cpu.Put(0, offset);
        _cpu.Put(2, offset);
    }

    private void PutCpuInfo(string vendor, int family, int model) =>
        _laptop.Put("proc/cpuinfo", $"processor\t: 0\nvendor_id\t: {vendor}\ncpu family\t: {family}\nmodel\t\t: {model}\nmodel name\t: 13th Gen Intel(R) Core(TM) i9-13900HX\n\nprocessor\t: 1");
}
