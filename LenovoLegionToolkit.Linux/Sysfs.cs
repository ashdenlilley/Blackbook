using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace LenovoLegionToolkit.Linux;

/// <summary>Reads and writes kernel attributes. Paths are relative to <paramref name="root"/>, which is "/" outside tests.</summary>
public partial class Sysfs(string root = "/")
{
    /// <summary>Returns null when the attribute is missing or the driver fails the read.</summary>
    public string? Read(string path)
    {
        try
        {
            return File.ReadAllText(Path.Combine(root, path)).Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public long? ReadNumber(string path) =>
        long.TryParse(Read(path), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;

    public string FullPath(string path) => Path.Combine(root, path);

    public bool Exists(string path) => File.Exists(Path.Combine(root, path));

    public bool DirectoryExists(string path) => Directory.Exists(Path.Combine(root, path));

    public IReadOnlyList<string> Directories(string path)
    {
        try
        {
            return Directory.GetDirectories(Path.Combine(root, path))
                .Select(d => $"{path}/{Path.GetFileName(d)}")
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public void CheckWritable(string path) => OpenForWrite(path).Dispose();

    public virtual void Write(string path, string value)
    {
        using var stream = OpenForWrite(path);
        stream.Write(Encoding.ASCII.GetBytes(value));
    }

    // Unbuffered and without truncation: a driver sees one write(), and its error surfaces here.
    private FileStream OpenForWrite(string path) =>
        new(Path.Combine(root, path), FileMode.Open, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0);
}
