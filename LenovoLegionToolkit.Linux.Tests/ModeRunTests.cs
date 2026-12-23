using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

/// <summary>Most of these use real processes and pipes; only sudo is left out.</summary>
public sealed class ModeRunTests : IDisposable
{
    private readonly FakeLaptop _laptop = FakeLaptop.Full("balanced");

    private string Marker => Path.Combine(_laptop.Root, "marker");
    private string? Mode => _laptop.Read($"{FakeLaptop.Profile}/profile");

    public void Dispose() => _laptop.Dispose();

    [Theory]
    [InlineData("exit 0", 0)]
    [InlineData("exit 7", 7)]
    [InlineData("kill -INT $$", 130)]
    public void SwitchesForTheCommandAndPassesOnItsExitCode(string script, int exitCode)
    {
        var (code, output, error) = Finish(Start("run", "--", "sh", "-c", $"cat '{_laptop.FullPath(FakeLaptop.Profile)}/profile'; {script}"));

        Assert.Equal((exitCode, "performance"), (code, output.Trim()));
        Assert.Contains("The power mode is balanced again.", error);
        Assert.Equal("balanced", Mode);
    }

    [Fact]
    public void GivesTheCommandItsArgumentsInputAndFolder()
    {
        using var process = Start("run", "--mode", "low-power", "--", "sh", "-c", "cat; pwd; printf '%s\\n' \"$@\"", "sh", "--dry-run", "--mode", "a b", "--");
        process.StandardInput.Write("typed\n");
        process.StandardInput.Close();

        Assert.Equal(["typed", _laptop.Root, "--dry-run", "--mode", "a b", "--"], Finish(process).Output.TrimEnd().Split('\n'));
    }

    [Fact]
    public void LeavesTheSignalsOfTheCommandAlone()
    {
        // "yes" must die of the broken pipe, and a hangup that nohup switched off must stay off.
        var info = Info("run", "--", "bash", "-c", "yes | head -1 >/dev/null; echo ${PIPESTATUS[0]}; kill -HUP $$; echo alive");
        info.ArgumentList.Insert(0, info.FileName);
        info.ArgumentList.Insert(0, "sh");
        info.ArgumentList.Insert(0, "trap '' HUP; exec \"$@\"");
        info.ArgumentList.Insert(0, "-c");
        info.FileName = "sh";

        Assert.Equal("141\nalive\n", Finish(Process.Start(info)!).Output);
    }

    [Fact]
    public void RestoresWhenItIsKilled()
    {
        using var process = Start("run", "--", "sleep", "3");
        WaitFor("performance");
        process.Kill();

        WaitFor("balanced");
    }

    [Fact]
    public void PassesOnARequestToEnd()
    {
        using var process = Start("run", "--", "sh", "-c", $"trap 'exit 9' TERM; touch '{Marker}'; while :; do sleep 0.05; done");
        Until(() => File.Exists(Marker));
        Signal("TERM", process);

        Assert.Equal(9, Finish(process).ExitCode);
        Assert.Equal("balanced", Mode);
    }

    [Fact]
    public void LeavesAModeAloneThatSomethingElseSetMeanwhile()
    {
        var profile = $"{_laptop.FullPath(FakeLaptop.Profile)}/profile";
        var (code, _, error) = Finish(Start("run", "--", "sh", "-c", $"echo low-power > '{profile}'"));

        Assert.Equal(0, code);
        Assert.Contains("changed to low-power meanwhile", error);
        Assert.Equal("low-power", Mode);
    }

    [Theory]
    [InlineData("performance")]
    [InlineData("custom")]
    public void OnlyRunsTheCommandWhenTheModeIsAlreadySet(string mode)
    {
        _laptop.Put($"{FakeLaptop.Profile}/profile", mode);
        var (code, _, _) = Run(NoHelper(), "run", "--mode", mode, "--", "sh", "-c", $"touch '{Marker}'; exit 3");

        Assert.Equal(3, code);
        Assert.True(File.Exists(Marker));
        Assert.Equal(mode, Mode);
    }

    [Fact]
    public void RefusesAsRoot() => ExpectNotRun(new() { IsRoot = true, Elevate = NoHelper().Elevate }, "with sudo or as root");

    [Fact]
    public void RefusesToLoseCustomLimits()
    {
        _laptop.Put($"{FakeLaptop.Profile}/profile", "custom");
        ExpectNotRun(NoHelper(), "firmware drops its limits");
        Assert.Equal("custom", Mode);
    }

    [Fact]
    public void NeverChoosesAnotherModeByItself()
    {
        _laptop.Put($"{FakeLaptop.Profile}/choices", "low-power balanced max-power custom");
        ExpectNotRun(NoHelper(), "Choices: low-power, balanced, max-power, custom");
    }

    [Fact]
    public void DoesNotRunTheCommandWithoutTheHelper()
    {
        ExpectNotRun(Helper("exit 1"), "was not switched");
        ExpectNotRun(Helper("echo 'Setting it failed.'"), "Setting it failed.");
        ExpectNotRun(new() { IsRoot = false, Elevate = _ => new("/nonexistent/sudo") }, "Cannot start /nonexistent/sudo");
    }

    [Fact]
    public void SaysWhenTheModeWasNotRestored()
    {
        var run = Helper($"echo performance > '{_laptop.FullPath(FakeLaptop.Profile)}/profile'; echo ready", TimeSpan.FromMilliseconds(100));
        var (code, _, error) = Run(run, "run", "--", "true");

        Assert.Equal(0, code);
        Assert.Contains("COULD NOT RESTORE the power mode: it is performance and was balanced", error);
    }

    [Theory]
    [InlineData(1, "command is missing")]
    [InlineData(127, "command not found", "blackbook-no-such-command")]
    [InlineData(127, "command not found", "LenovoLegionToolkit.Linux.Tests.dll")] // The working directory is not searched.
    [InlineData(126, "not executable", "/etc/passwd")]
    public void ChecksTheCommandFirst(int exitCode, string message, params string[] command)
    {
        Assert.True(File.Exists("LenovoLegionToolkit.Linux.Tests.dll"));
        var (code, _, error) = Run(NoHelper(), ["run", "--", .. command]);
        Assert.Equal(exitCode, code);
        Assert.Contains(message, error);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("run", "make")]
    [InlineData("run", "--mode", "--", "make")]
    [InlineData("mode", "performance", "--", "--dry-run")]
    public void NeedsTheSeparator(params string[] args) => Assert.Equal(2, Run(NoHelper(), args).ExitCode);

    [Fact]
    public void ShowsADryRun()
    {
        var run = new ModeRun { IsRoot = false, Elevate = _ => new("false") };
        var (code, output, _) = Run(run, "run", "--dry-run", "--", "touch", Marker);

        Assert.Equal(0, code);
        Assert.Contains("balanced -> performance", output);
        Assert.Contains($"Would run as you: touch {Marker}", output);
        Assert.False(File.Exists(Marker));
        Assert.Equal("balanced", Mode);
    }

    [Theory]
    [InlineData("input")]
    [InlineData("output")]
    [InlineData("TERM")]
    public void TheHelperRestoresAtTheEnd(string end)
    {
        using var helper = Start(ModeRun.Helper, "performance");
        Assert.Equal("ready", helper.StandardOutput.ReadLine());
        Assert.Equal("performance", Mode);

        Signal("HUP", helper);
        Thread.Sleep(300);
        Assert.Equal("performance", Mode);

        if (end == "input")
            helper.StandardInput.Close();
        else if (end == "output")
            helper.StandardOutput.Close();
        else
            Signal("TERM", helper);
        WaitFor("balanced");
        Assert.True(helper.WaitForExit(10_000));
    }

    [Fact]
    public void TheHelperWorksWithoutAnInput()
    {
        // As sudo-rs starts it.
        using var helper = Process.Start(new ProcessStartInfo("sh", ["-c", ": | \"$@\"", "sh", "dotnet", .. Info(ModeRun.Helper, "performance").ArgumentList]) { RedirectStandardOutput = true })!;
        Assert.Equal("ready", helper.StandardOutput.ReadLine());
        Thread.Sleep(300);
        Assert.Equal("performance", Mode);

        helper.StandardOutput.Close();
        WaitFor("balanced");
    }

    [Fact]
    public void TheHelperRestoresWhenNobodyListens()
    {
        Assert.Equal(0, ModeRun.Hold("performance", _laptop, new BrokenWriter(), () => { }, default));
        Assert.Equal(["profile=performance", "profile=balanced"], _laptop.Writes);
    }

    [Fact]
    public void TheHelperReportsAFailedWrite()
    {
        _laptop.Intercept = (_, value) => value == "performance";
        var output = new StringWriter();

        Assert.Equal(1, ModeRun.Hold("performance", _laptop, output, () => Assert.Fail("It must not wait."), default));
        Assert.DoesNotContain("ready", output.ToString());
        Assert.Equal("balanced", Mode);
    }

    [Fact]
    public void OnlyAFileOfRootRunsAsRoot()
    {
        File.WriteAllText(Marker, "");
        Assert.Null(Elevation.ToolRefusal("/etc/passwd"));
        Assert.Contains("can be changed without root", Elevation.ToolRefusal(Marker));
        Assert.Contains("not installed", Elevation.ToolRefusal("/nonexistent/blackbook"));
    }

    private void ExpectNotRun(ModeRun run, string reason)
    {
        var (code, _, error) = Run(run, "run", "--", "touch", Marker);
        Assert.Equal(1, code);
        Assert.Contains(reason, error);
        Assert.Contains("The command was not run.", error);
        Assert.False(File.Exists(Marker));
    }

    private (int ExitCode, string Output, string Error) Run(ModeRun run, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        return (Program.Run(args, _laptop, output, error, modeRun: run), output.ToString(), error.ToString());
    }

    private static ModeRun NoHelper() => new() { IsRoot = false, Elevate = _ => throw new InvalidOperationException("Nothing may run as root here.") };

    private static ModeRun Helper(string script, TimeSpan? timeout = null) => new()
    {
        IsRoot = false,
        RestoreTimeout = timeout ?? TimeSpan.FromSeconds(10),
        Elevate = _ => new("sh", ["-c", script]) { RedirectStandardInput = true, RedirectStandardOutput = true }
    };

    private ProcessStartInfo Info(params string[] args)
    {
        var info = Demo.ModeRun(_laptop).Elevate(args);
        info.RedirectStandardError = true;
        info.WorkingDirectory = _laptop.Root;
        return info;
    }

    private Process Start(params string[] args) => Process.Start(Info(args))!;

    private static (int ExitCode, string Output, string Error) Finish(Process process)
    {
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        Assert.True(process.WaitForExit(20_000));
        return (process.ExitCode, output.Result, error.Result);
    }

    private static void Signal(string name, Process process) => Process.Start("kill", [$"-{name}", $"{process.Id}"]).WaitForExit();

    private void WaitFor(string mode) => Until(() => Mode == mode);

    private static void Until(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(condition, 10_000));

    private sealed class BrokenWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("Broken pipe");
    }
}
