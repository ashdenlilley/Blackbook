using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace LenovoLegionToolkit.Linux;

/// <summary>
/// Another power mode for as long as one command takes. This process and the command never have root rights. A root helper,
/// <see cref="Hold"/>, sets the mode, waits until the pipes to this process close and restores. The kernel closes them however
/// this process ends, and nobody has to type a password after a long build.
/// </summary>
public sealed class ModeRun
{
    /// <summary>The hidden command of the helper.</summary>
    public const string Helper = "mode-while";
    public const string DefaultMode = "performance";

    private const string Ready = "ready";
    private const int Interrupted = 130;
    private const int NotExecutable = 126;
    private const int NotFound = 127;

    public bool IsRoot { get; init; } = Environment.IsPrivilegedProcess;

    public TimeSpan RestoreTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>What the helper waits for before it restores; tests replace it.</summary>
    public Action WaitForCaller { get; init; } = WaitForPipes;

    /// <summary>Starts the installed tool as root, or throws; tests replace it.</summary>
    public Func<string[], ProcessStartInfo> Elevate { get; init; } = Elevation.Command;

    public int Run(string name, string[] command, bool dryRun, Sysfs sysfs, TextWriter output, TextWriter error, CancellationToken stop)
    {
        if (IsRoot)
            throw new CommandException("Do not run this with sudo or as root: the command would get root rights too. Blackbook asks for the password itself. The command was not run.");
        if (command.Length == 0)
            throw new CommandException("The command is missing: blackbook run -- <command> [args...]");

        if (Resolve(command[0]) is not { } program)
        {
            error.WriteLine($"{command[0]}: command not found. Nothing was changed.");
            return NotFound;
        }

        if (access(program, ExecuteAccess) != 0)
        {
            error.WriteLine($"{command[0]}: not executable. Nothing was changed.");
            return NotExecutable;
        }

        var mode = PowerMode.Find(sysfs);
        ProcessStartInfo? elevated;
        string? previous;
        try
        {
            var change = Plan(mode, name);
            previous = change?.Previous;
            elevated = change is null ? null : Elevate([Helper, name]);
        }
        catch (CommandException e)
        {
            throw new CommandException($"{e.Message} The command was not run.");
        }

        if (dryRun)
        {
            output.WriteLine(previous is null ? $"The power mode is already {name}; it would stay." : $"Would set power mode: {previous} -> {name}");
            output.WriteLine($"Would run as you: {string.Join(' ', command)}");
            if (previous is not null)
                output.WriteLine($"Would set the power mode back to {previous}, unless something else changed it meanwhile");
            return 0;
        }

        if (elevated is null)
            return Execute(command, program, error);

        var source = AutoMode.HandledSource(sysfs);
        using var helper = Start(elevated);
        if (helper.StandardOutput.ReadLine() is var answer && answer != Ready)
            throw new CommandException($"{answer ?? "The power mode was not switched."} The command was not run.");

        error.WriteLine($"The power mode is {name} until the command ends.");
        try
        {
            return stop.IsCancellationRequested ? Interrupted : Execute(command, program, error);
        }
        finally
        {
            helper.StandardInput.Close();
            helper.StandardOutput.Close();
            error.WriteLine(Outcome(mode!, name, previous!, () => IsForNewSource(sysfs, name, source)));
        }
    }

    /// <summary>The previous mode belongs to the old power source, so it must not replace the automatic one for the new source.</summary>
    private static bool IsForNewSource(Sysfs sysfs, string name, string? source) => name != PowerMode.Custom && AutoMode.HasSwitched(sysfs, source);

    private string Outcome(PowerMode mode, string name, string previous, Func<bool> isForNewSource)
    {
        if (mode.Current == name && isForNewSource())
            return $"The power mode stays {name}, which is the automatic one for the new power source.";

        var current = mode.Current;
        for (var clock = Stopwatch.StartNew(); (current is null || current == name) && clock.Elapsed < RestoreTimeout; current = mode.Current)
            Thread.Sleep(50);

        return current == previous ? $"The power mode is {previous} again."
            : current == name || current is null ? $"COULD NOT RESTORE the power mode: it is {current ?? "unreadable"} and was {previous}. Set it with \"sudo blackbook mode {previous}\"."
            : $"The power mode was changed to {current} meanwhile, so it was left alone.";
    }

    /// <summary>The helper: runs as root, sets the mode and restores it after <paramref name="waitForCaller"/>.</summary>
    public static int Hold(string name, Sysfs sysfs, TextWriter output, Action waitForCaller, CancellationToken stop)
    {
        using var ended = new ManualResetEventSlim();
        using var cancel = stop.Register(ended.Set);
        // A hangup alone says nothing about the command, which may ignore it; the pipes do.
        using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, c => c.Cancel = true);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c =>
        {
            c.Cancel = true;
            ended.Set();
        });

        try
        {
            var mode = PowerMode.Find(sysfs);
            var source = AutoMode.HandledSource(sysfs);
            var change = Plan(mode, name) ?? throw new CommandException($"The power mode was changed to {name} by something else just now.");
            Changes.Apply(sysfs, [change]);
            Say(Ready);

            new Thread(() =>
            {
                waitForCaller();
                ended.Set();
            }) { IsBackground = true }.Start();
            ended.Wait();

            if (mode!.Current == name && !IsForNewSource(sysfs, name, source))
                Changes.Apply(sysfs, [mode.Set(change.Previous)]);
            return 0;
        }
        catch (CommandException e)
        {
            Say(e.Message);
            return 1;
        }

        // The other end may be gone, which must not get in the way of the restore.
        void Say(string text)
        {
            try
            {
                output.WriteLine(text);
                output.Flush();
            }
            catch (IOException) { }
        }
    }

    /// <summary>Returns when the process that started the helper closed its end of a pipe, or is gone.</summary>
    private static void WaitForPipes()
    {
        // sudo-rs -b replaces the input with an empty one, so that only the output tells. The original sudo may pass on
        // the output itself when it keeps a log, so that only the input tells.
        PollRequest[] pipes = [new() { File = 0 }, new() { File = 1 }];
        poll(pipes, 1, 0);
        if (pipes[0].Result != 0)
            pipes[0].File = -1;

        while (poll(pipes, 2, -1) < 0 && Marshal.GetLastPInvokeError() == InterruptedCall) { }
    }

    /// <summary>Returns null when the mode is already set.</summary>
    private static Change? Plan(PowerMode? mode, string name)
    {
        if (mode is null)
            throw new CommandException($"The power mode is {PowerMode.Unavailable}.");

        var change = mode.Set(name);
        if (change.Previous == name)
            return null;
        if (change.Previous == PowerMode.Custom)
            throw new CommandException("The power mode is \"custom\", and the firmware drops its limits when the mode changes. Choose another mode first, or add \"--mode custom\" to keep it. Nothing was changed.");
        if (!mode.Choices.Contains(change.Previous))
            throw new CommandException($"The power mode is \"{change.Previous}\", which could not be restored. Nothing was changed.");
        return change;
    }

    private static Process Start(ProcessStartInfo info)
    {
        try
        {
            return Process.Start(info)!;
        }
        catch (Win32Exception e)
        {
            throw new CommandException($"Cannot start {info.FileName}: {e.Message}. The command was not run.");
        }
    }

    private static int Execute(string[] command, string program, TextWriter error)
    {
        // Ctrl+C reaches the command by itself, because it shares the process group. These two may be sent to this process alone.
        var started = new TaskCompletionSource<int>();
        using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, PassOn);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, PassOn);
        try
        {
            using var process = StartCommand(new ProcessStartInfo(program, command.Skip(1)) { UseShellExecute = false });
            started.SetResult(process.Id);
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Win32Exception e)
        {
            error.WriteLine($"{command[0]}: {e.Message}");
            return NotExecutable;
        }

        void PassOn(PosixSignalContext context)
        {
            context.Cancel = true;
            var signal = context.Signal == PosixSignal.SIGHUP ? 1 : 15;
            started.Task.ContinueWith(id => kill(id.Result, signal), TaskContinuationOptions.OnlyOnRanToCompletion);
        }
    }

    internal static Process StartCommand(ProcessStartInfo info)
    {
        // .NET ignores a broken pipe, and the command would inherit that: "yes | head -1" in a build would then fail.
        signal(BrokenPipe, DefaultAction);
        try
        {
            return Process.Start(info)!;
        }
        finally
        {
            signal(BrokenPipe, Ignore);
        }
    }

    // Process.Start would also look next to blackbook and in the working directory, which a shell does not do.
    internal static string? Resolve(string name)
    {
        IEnumerable<string> candidates = name.Contains('/')
            ? [name]
            : (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin").Split(':').Select(d => Path.Combine(d, name));
        var files = candidates.Where(c => name.Length > 0 && File.Exists(c)).Select(Path.GetFullPath).ToArray();
        return files.FirstOrDefault(f => access(f, ExecuteAccess) == 0) ?? files.FirstOrDefault();
    }

    private const int ExecuteAccess = 1;
    private const int InterruptedCall = 4;
    private const int BrokenPipe = 13;
    private const nint DefaultAction = 0;
    private const nint Ignore = 1;

    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int kill(int process, int signal);

    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint signal(int number, nint action);

    // No requested events: a closed other end is always reported.
    [DllImport("libc", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int poll([In, Out] PollRequest[] requests, nuint count, int timeout);

    [StructLayout(LayoutKind.Sequential)]
    private struct PollRequest
    {
        public int File;
        public short Events;
        public short Result;
    }
}
