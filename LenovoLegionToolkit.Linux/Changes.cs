using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace LenovoLegionToolkit.Linux;

/// <summary>A request that was refused, or that failed; the message is shown to the user.</summary>
public sealed class CommandException(string message) : Exception(message);

public sealed record Change(string Name, string Path, string Previous, string Value, Func<string?> ReadBack)
{
    public override string ToString() => $"{Name}: {Previous} -> {Value}";
}

public static class Changes
{
    /// <summary>Applies all changes, or puts the previous values back and throws.</summary>
    public static void Apply(Sysfs sysfs, IReadOnlyList<Change> changes)
    {
        CheckWritable(sysfs, changes.Select(c => c.Path));

        var attempted = new Stack<Change>();
        foreach (var change in changes)
        {
            attempted.Push(change);
            var error = TryWrite(sysfs, change.Path, change.Value);

            // Re-check the earlier ones too: the firmware may adjust one limit when another changes.
            if (error is null && attempted.FirstOrDefault(c => !Holds(c, c.Value)) is { } wrong)
                error = $"{wrong.Name} reads back as {wrong.ReadBack() ?? "unreadable"} instead of {wrong.Value}";

            if (error is not null)
                throw new CommandException($"Setting {change.Name} to {change.Value} failed: {error}. {Restore(sysfs, attempted)}");
        }
    }

    public static void CheckWritable(Sysfs sysfs, IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try
            {
                sysfs.CheckWritable(path);
            }
            catch (UnauthorizedAccessException)
            {
                throw new CommandException(Environment.IsPrivilegedProcess
                    ? $"The kernel does not allow writing /{path}. Nothing was changed."
                    : "Changing this needs root; run the same command with sudo. Nothing was changed.");
            }
            catch (IOException e)
            {
                throw new CommandException($"Cannot open /{path}: {e.Message}. Nothing was changed.");
            }
        }
    }

    private static string Restore(Sysfs sysfs, IReadOnlyCollection<Change> attempted)
    {
        foreach (var change in attempted)
            TryWrite(sysfs, change.Path, change.Previous);

        var failed = attempted.Where(c => !Holds(c, c.Previous)).ToArray();
        return failed.Length == 0
            ? "The previous values were restored."
            : "COULD NOT RESTORE " + string.Join(", ", failed.Select(c => $"{c.Name} (was {c.Previous}, now {c.ReadBack() ?? "unreadable"})")) + ".";
    }

    private static string? TryWrite(Sysfs sysfs, string path, string value)
    {
        try
        {
            sysfs.Write(path, value);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message.TrimEnd('.');
        }
    }

    // The embedded controller may need a moment before it reports a new value.
    private static bool Holds(Change change, string value)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (change.ReadBack() == value)
                return true;
            Thread.Sleep(50);
        }

        return false;
    }
}
