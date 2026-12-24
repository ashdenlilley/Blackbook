using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace LenovoLegionToolkit.Linux;

/// <summary>What may run through pkexec, whose password prompt covers every command of this program for a few minutes.</summary>
public static class Elevation
{
    /// <summary>The only file that is ever run as root. The path is fixed, so that nothing in the user's environment can point it elsewhere.</summary>
    public const string Tool = "/opt/blackbook/blackbook";

    // The other commands need no root, and "measure --file" would let any program of the user write files as root.
    private static readonly string[] Allowed = ["mode", "limits", "conservation", "charge-type", "reset", "gpu", "cpu-voltage"];

    /// <summary>Returns why the command is refused, or null.</summary>
    public static string? Refusal(string[] args) => Refusal(args, Environment.GetEnvironmentVariable("PKEXEC_UID"));

    // The helper of "run" can do no more than "mode" twice.
    public static string? Refusal(string[] args, string? pkexecUser) =>
        pkexecUser is null || args is [ModeRun.Helper, _] or ["auto", "on" or "off", ..] || TuningCommands.IsChange(args) || (args.FirstOrDefault() is { } command && Allowed.Contains(command))
            ? null
            : $"Only these commands may run through pkexec: {string.Join(", ", Allowed)}, auto on, auto off, tuning save, tuning load, tuning off. Run the others without it.";

    /// <summary>The installed tool as root, with its input and output on pipes.</summary>
    public static ProcessStartInfo Command(string[] args)
    {
        if (ToolRefusal(Tool) is { } refusal)
            throw new CommandException(refusal);

        // After the password, sudo -b leaves the foreground: otherwise it would compete with the command for the keyboard,
        // and Ctrl+C would reach it as well.
        string[] all = HasTerminal() ? ["sudo", "-b", "--", Tool, .. args] : ["pkexec", Tool, .. args];
        return new(all[0], all[1..]) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
    }

    /// <summary>Returns why this file must not run as root, or null: only root may be able to replace it.</summary>
    public static string? ToolRefusal(string tool)
    {
        if (!File.Exists(tool))
            return $"Blackbook is not installed at {tool}, and only the installed one may run as root. Run sudo ./install.sh from the download.";

        for (var path = tool; path is not null; path = Path.GetDirectoryName(path))
        {
            var info = new byte[256];
            if (statx(-1, path, NoFollow, BasicStats, info) != 0)
                return $"The owner of {path} cannot be read, so {tool} is not run as root.";

            var owner = BitConverter.ToUInt32(info, 20);
            var mode = BitConverter.ToUInt16(info, 28);
            if (owner != 0 || (mode & OthersCanWrite) != 0)
                return $"{path} can be changed without root, so {tool} is not run as root. Check its owner and permissions.";
        }

        return null;
    }

    private static bool HasTerminal()
    {
        try
        {
            File.OpenHandle("/dev/tty").Dispose();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private const int NoFollow = 0x100; // A link has all permission bits set, so it is refused.
    private const uint BasicStats = 0x7ff;
    private const int OthersCanWrite = 0b000_010_010;

    // Unlike stat, its layout is the same on every architecture.
    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] result);
}
