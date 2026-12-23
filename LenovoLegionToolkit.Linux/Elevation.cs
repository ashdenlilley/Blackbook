using System;
using System.Linq;

namespace LenovoLegionToolkit.Linux;

/// <summary>What may run through pkexec, whose password prompt covers every command of this program for a few minutes.</summary>
public static class Elevation
{
    // The other commands need no root, and "measure --file" would let any program of the user write files as root.
    private static readonly string[] Allowed = ["mode", "limits", "conservation", "charge-type", "reset", "gpu", "cpu-voltage"];

    /// <summary>Returns why the command is refused, or null.</summary>
    public static string? Refusal(string[] args) => Refusal(args, Environment.GetEnvironmentVariable("PKEXEC_UID"));

    public static string? Refusal(string[] args, string? pkexecUser) =>
        pkexecUser is null || (args.FirstOrDefault() is { } command && Allowed.Contains(command))
            ? null
            : $"Only these commands may run through pkexec: {string.Join(", ", Allowed)}. Run the others without it.";
}
