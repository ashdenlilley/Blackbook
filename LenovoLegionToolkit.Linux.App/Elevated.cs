using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace LenovoLegionToolkit.Linux.App;

/// <summary>
/// The installed command line tool. The path is fixed on purpose: the password prompt names it, and nothing in the
/// user's environment can point the root command elsewhere.
/// </summary>
public static class Elevated
{
    public const string Tool = "/opt/blackbook/blackbook";

    /// <summary>Returns why nothing can be changed, or null.</summary>
    public static string? Unavailable => File.Exists(Tool) ? null : $"Blackbook is not installed at {Tool}, so nothing can be changed here. Run sudo ./install.sh from the download.";

    /// <summary>Runs with root rights after the system has asked for the password.</summary>
    public static ProcessStartInfo Change(IReadOnlyList<string> args) => Start("pkexec", [Tool, .. args]);

    /// <summary>Runs as the user.</summary>
    public static ProcessStartInfo Read(IReadOnlyList<string> args) => Start(Tool, args);

    // A list of arguments, never a command line for a shell.
    private static ProcessStartInfo Start(string program, IReadOnlyList<string> args)
    {
        var info = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = "/"
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        return info;
    }
}
