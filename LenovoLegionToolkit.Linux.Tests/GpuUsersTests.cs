using System;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

public sealed class GpuUsersTests : IDisposable
{
    private const string Drm = $"{FakeGpu.Device}/drm";

    private readonly FakeLaptop _laptop = FakeLaptop.Full();

    public GpuUsersTests()
    {
        _laptop.Put("etc/passwd", "root:x:0:0:root:/root:/bin/bash\nstudent:x:1000:1000::/home/student:/bin/bash");
        _laptop.Put($"{FakeGpu.Device}/power/control", "auto");
        _laptop.Put($"{Drm}/card1/dev", "226:1");
        _laptop.Put($"{Drm}/renderD129/dev", "226:129");
        _laptop.PutProcess(1, "systemd", 0, "/dev/null");
    }

    public void Dispose()
    {
        // No test may wake the GPU.
        Assert.Equal(0, _laptop.Gpu!.Opened);
        _laptop.Dispose();
    }

    [Fact]
    public void ListsEachProgramOnce()
    {
        _laptop.PutProcess(200, "python3", 1000, "/dev/nvidia0", "/dev/nvidiactl", "/dev/nvidia0", "socket:[1]");
        _laptop.PutProcess(30, "Xorg", 0, "/dev/dri/card1", "/dev/dri/renderD129", "/dev/nvidia0");
        _laptop.PutProcess(300, "game", 4242, "/dev/dri/renderD129");

        var users = GpuUsers.Read(_laptop);

        Assert.Equal([(30, "Xorg", "root"), (200, "python3", "student"), (300, "game", "uid 4242")], users.Users.Select(u => (u.Pid, u.Name, u.User)));
        Assert.Equal(["card1", "renderD129", "nvidia0"], users.Users[0].Access);
        Assert.Equal(["nvidia0"], users.Users[1].Access);
        Assert.Equal("rendering (renderD129)", users.Users[2].AccessText);
        Assert.True(users.Complete);
        Assert.Null(users.Incomplete);
        Assert.Equal("The GPU is awake, and 3 programs have it open.", users.Conclusion);
    }

    [Fact]
    public void LeavesTheOtherGpuOut()
    {
        _laptop.Put("sys/bus/pci/devices/0000:00:02.0/vendor", "0x8086");
        _laptop.Put("sys/bus/pci/devices/0000:00:02.0/class", "0x030000");
        _laptop.Put("sys/bus/pci/devices/0000:00:02.0/drm/renderD128/dev", "226:128");
        _laptop.PutProcess(40, "firefox", 1000, "/dev/dri/renderD128", "/dev/dri/card0", "/dev/dri/card11", "/tmp/dev/nvidia0");

        Assert.Empty(GpuUsers.Read(_laptop).Users);
    }

    [Fact]
    public void DoesNotTakeControlFilesForUse()
    {
        _laptop.PutProcess(50, "monitor", 1000, "/dev/nvidiactl", "/dev/nvidia-uvm", "/dev/nvidia-modeset");

        var users = GpuUsers.Read(_laptop);

        Assert.Empty(users.Users);
        Assert.Equal(["nvidia-modeset", "nvidia-uvm", "nvidiactl"], Assert.Single(users.HelpersOnly).Access);
        Assert.Contains("do not keep the GPU awake by themselves: monitor (50)", _laptop.Run("gpu", "users").Output);
    }

    [Fact]
    public void SaysHowManyProcessesCouldNotBeChecked()
    {
        _laptop.PutProcess(60, "secret", 0, "/dev/nvidia0");
        _laptop.PutProcess(61, "secret", 0, "/dev/nvidia0");
        // Neither has files, so they would only inflate the number.
        _laptop.PutProcess(62, "kworker/0:0 (x)", 0);
        _laptop.Put("proc/62/stat", "62 (kworker/0:0 (x)) I 2 0 0 0 -1 69238880 0");
        _laptop.PutProcess(63, "gone", 0);
        _laptop.Put("proc/63/stat", "63 (gone) Z 1 63 63 0 -1 4194304 0");
        _laptop.BeforeOpenFiles = p =>
        {
            if (p != "proc/1")
                throw new UnauthorizedAccessException();
        };

        var (exitCode, output, _) = _laptop.Run("gpu", "users");

        Assert.Equal(0, exitCode);
        Assert.Contains("no program was found", output);
        Assert.Contains("a program that could not be checked", output);
        Assert.Contains("2 processes could not be checked, so the list may be incomplete. Run \"sudo blackbook gpu users\"", output);
        Assert.False(GpuUsers.Read(_laptop).Complete);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void ReportsRealPermissions()
    {
        if (Environment.UserName == "root")
            return; // Root may read everything.

        _laptop.PutProcess(60, "secret", 0, "/dev/nvidia0");
        var fd = _laptop.FullPath("proc/60/fd");
        File.SetUnixFileMode(fd, UnixFileMode.None);
        try
        {
            Assert.Equal(1, GpuUsers.Read(_laptop).Unchecked);
        }
        finally
        {
            File.SetUnixFileMode(fd, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void SaysWhenOtherProcessesAreHidden()
    {
        _laptop.Remove("proc/1");
        Assert.Contains("hides the programs of other users", _laptop.Run("gpu", "users").Output);
    }

    [Fact]
    public void IgnoresAProcessThatEndsMeanwhile()
    {
        _laptop.PutProcess(70, "short", 1000, "/dev/nvidia0");
        _laptop.PutProcess(71, "stays", 1000, "/dev/nvidia0");
        _laptop.BeforeOpenFiles = p =>
        {
            if (p == "proc/70")
                _laptop.Remove(p);
        };

        var users = GpuUsers.Read(_laptop);

        Assert.Equal(71, Assert.Single(users.Users).Pid);
        Assert.Equal(0, users.Unchecked);
    }

    [Fact]
    public void SaysThatTheGpuSleeps()
    {
        _laptop.Put($"{FakeGpu.Device}/power/runtime_status", "suspended");
        _laptop.Put($"{FakeGpu.Device}/power/runtime_active_time", "720000");
        _laptop.Put($"{FakeGpu.Device}/power/runtime_suspended_time", "93780000");

        var output = _laptop.Run("gpu", "users").Output;
        Assert.StartsWith("The GPU is asleep now.", output);
        Assert.Contains("awake 12 min, asleep 26 h 3 min", output);
        Assert.DoesNotContain("Possible", output);

        _laptop.PutProcess(80, "Xorg", 0, "/dev/nvidia0");
        Assert.StartsWith("The GPU is asleep now, although 1 program has it open.", _laptop.Run("gpu", "users").Output);
    }

    [Fact]
    public void StatesOnlyReasonsThatItRead()
    {
        var users = GpuUsers.Read(_laptop);
        Assert.Empty(users.Findings);
        Assert.StartsWith("Possible reasons that were not checked", users.Possible);

        _laptop.Put($"{FakeGpu.Device}/power/control", "on");
        _laptop.Put("proc/driver/nvidia/params", "EnableMSI: 1\nDynamicPowerManagement: 0\nDynamicPowerManagementVideoMemoryThreshold: 200");
        _laptop.Put($"{Drm}/card1/card1-HDMI-A-1/status", "connected");
        _laptop.Put($"{Drm}/card1/card1-DP-1/status", "disconnected");

        users = GpuUsers.Read(_laptop);
        Assert.Equal(3, users.Findings.Count);
        Assert.Contains("power/control is \"on\"", users.Findings[0]);
        Assert.Contains("NVreg_DynamicPowerManagement is 0", users.Findings[1]);
        Assert.EndsWith(": HDMI-A-1.", users.Findings[2]);
    }

    [Fact]
    public void DoesNotGuessTheState()
    {
        _laptop.Put($"{FakeGpu.Device}/power/runtime_status", "unsupported");
        var users = GpuUsers.Read(_laptop);
        Assert.Null(users.Asleep);
        Assert.StartsWith("The kernel does not say", users.Conclusion);
    }

    [Fact]
    public void RefusesWithoutExactlyOneNvidiaGpu()
    {
        _laptop.Put("sys/bus/pci/devices/0000:05:00.0/vendor", "0x10de");
        _laptop.Put("sys/bus/pci/devices/0000:05:00.0/class", "0x030000");
        Assert.Contains("more than one NVIDIA GPU", _laptop.Run("gpu", "users").Error);

        _laptop.Remove("sys/bus/pci/devices");
        var (exitCode, output, error) = _laptop.Run("gpu", "users", "--json");
        Assert.Equal((1, ""), (exitCode, output));
        Assert.Contains("no NVIDIA GPU found", error);
    }

    [Fact]
    public void WritesJson()
    {
        _laptop.PutProcess(90, "python3", 1000, "/dev/nvidia0");
        var json = JsonDocument.Parse(_laptop.Run("gpu", "users", "--json").Output).RootElement;

        Assert.False(json.GetProperty("asleep").GetBoolean());
        Assert.True(json.GetProperty("complete").GetBoolean());
        Assert.Equal("auto", json.GetProperty("control").GetString());
        var user = json.GetProperty("users")[0];
        Assert.Equal((90, "python3", "student", "nvidia0"), (user.GetProperty("pid").GetInt32(), user.GetProperty("name").GetString(), user.GetProperty("user").GetString(), user.GetProperty("access")[0].GetString()));
    }

    [Fact]
    public void KeepsControlCharactersOutOfTheTerminal()
    {
        _laptop.PutProcess(95, "bad", 1000, "/dev/nvidia0");
        _laptop.Put("proc/95/comm", "\u001b[2Jbad\nname");
        Assert.Equal("?[2Jbad?name", Assert.Single(GpuUsers.Read(_laptop).Users).Name);
    }

    [Fact]
    public void ChangesNothing()
    {
        Assert.Equal(0, _laptop.Run("gpu", "users").ExitCode);
        Assert.Equal(2, _laptop.Run("gpu", "users", "--dry-run").ExitCode);
        Assert.Empty(_laptop.Writes);
        Assert.Empty(_laptop.Gpu!.Writes);
    }
}
