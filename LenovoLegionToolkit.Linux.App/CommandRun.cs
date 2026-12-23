using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace LenovoLegionToolkit.Linux.App;

/// <param name="ExitCode">Null when the program could not be started.</param>
public sealed record CommandResult(int? ExitCode, string Output)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>
/// One running command. For a trial its input stays open: "keep" keeps the new values, and closing it undoes them.
/// The input also closes when this window is gone, so the values never outlive a crash of the window.
/// </summary>
public sealed class CommandRun
{
    /// <summary>How the line starts that <see cref="Trial"/> prints once the new values are active.</summary>
    public const string AppliedPrefix = "Applied for ";

    private readonly object _lock = new();
    private readonly List<string> _lines = [];
    private readonly TaskCompletionSource<bool> _applied = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Process? _process;
    private bool _inputClosed;

    /// <summary>True once the trial runs; false when the command ended without one.</summary>
    public Task<bool> Applied => _applied.Task;

    public Task<CommandResult> Finished { get; }

    private CommandRun(ProcessStartInfo info, bool isTrial) => Finished = Task.Run(() => RunAsync(info, isTrial));

    public static CommandRun Start(ProcessStartInfo info, bool isTrial) => new(info, isTrial);

    /// <summary>Has no effect before the values are active, so nothing is kept unseen.</summary>
    public void Keep()
    {
        if (Applied is { IsCompletedSuccessfully: true, Result: true })
            CloseInput(Trial.KeepWord);
    }

    /// <summary>Can be called at any time; a command that has not applied anything yet undoes it right after.</summary>
    public void Undo() => CloseInput(null);

    private async Task<CommandResult> RunAsync(ProcessStartInfo info, bool isTrial)
    {
        try
        {
            using var process = Process.Start(info)!;
            lock (_lock)
                _process = _inputClosed ? null : process;
            if (!isTrial || _process is null)
            {
                _inputClosed = true;
                CloseQuietly(process, null);
            }

            await Task.WhenAll(ReadAsync(process.StandardOutput), ReadAsync(process.StandardError)).ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
            lock (_lock)
                _process = null;
            return new(process.ExitCode, Output);
        }
        catch (Exception e) when (e is Win32Exception or IOException)
        {
            return new(null, $"{info.FileName} could not be started: {e.Message}");
        }
        finally
        {
            _applied.TrySetResult(false);
        }
    }

    private string Output
    {
        get
        {
            lock (_lock)
                return string.Join(Environment.NewLine, _lines);
        }
    }

    private async Task ReadAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            lock (_lock)
                _lines.Add(line);
            if (line.StartsWith(AppliedPrefix, StringComparison.Ordinal))
                _applied.TrySetResult(true);
        }
    }

    private void CloseInput(string? answer)
    {
        lock (_lock)
        {
            if (_inputClosed)
                return;
            _inputClosed = true;
            if (_process is not null)
                CloseQuietly(_process, answer);
        }
    }

    private static void CloseQuietly(Process process, string? answer)
    {
        try
        {
            if (answer is not null)
                process.StandardInput.Write(answer + "\n");
            process.StandardInput.Close();
        }
        catch (IOException) { } // The command has already ended; its exit code tells how.
    }
}
