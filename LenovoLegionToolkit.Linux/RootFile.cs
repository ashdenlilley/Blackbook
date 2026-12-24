using System;
using System.IO;
using System.Text;

namespace LenovoLegionToolkit.Linux;

/// <summary>Files that only root changes and everyone may read, whatever the umask of root is.</summary>
internal static class RootFile
{
#pragma warning disable CA1416 // This program only runs on Linux.
    /// <summary>In one step, so that a power cut leaves no half file.</summary>
    public static void Write(Sysfs sysfs, string path, string text)
    {
        const UnixFileMode file = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        const UnixFileMode folder = file | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

        var target = sysfs.FullPath(path);
        var parent = Path.GetDirectoryName(target)!;
        if (!Directory.Exists(parent))
        {
            Directory.CreateDirectory(parent);
            File.SetUnixFileMode(parent, folder);
        }

        using (var stream = new FileStream($"{target}.new", FileMode.Create, FileAccess.Write))
        {
            stream.Write(Encoding.UTF8.GetBytes(text));
            stream.Flush(flushToDisk: true);
        }

        File.SetUnixFileMode($"{target}.new", file);
        File.Move($"{target}.new", target, true);
    }
#pragma warning restore CA1416

    /// <summary>Returns whether the file is gone.</summary>
    public static bool Delete(Sysfs sysfs, string path)
    {
        try
        {
            File.Delete(sysfs.FullPath(path));
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        return !sysfs.Exists(path);
    }
}
