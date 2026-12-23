using System;
using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Tuning;

/// <summary>Builds the text blocks Windows takes when a process is created without <c>System.Diagnostics.Process</c>.</summary>
public static class ProcessStartText
{
    /// <summary>Same quoting as <c>Process.Start</c>: the file is quoted once, the arguments are passed through untouched.</summary>
    public static string CommandLine(string file, string? arguments)
    {
        file = file.Trim();
        var quoted = file.Length > 1 && file.StartsWith('"') && file.EndsWith('"') ? file : $"\"{file}\"";
        return string.IsNullOrWhiteSpace(arguments) ? quoted : $"{quoted} {arguments}";
    }

    public static string EnvironmentBlock(IReadOnlyDictionary<string, string?> inherited, IReadOnlyDictionary<string, string?>? extra)
    {
        var variables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in inherited.Concat(extra ?? new Dictionary<string, string?>()))
            variables[key] = value;

        // Windows expects the block sorted by name; a value holding NUL would start a variable of its own.
        var lines = variables
            .Where(v => v.Value is not null)
            .OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase)
            .Select(v => $"{v.Key}={v.Value!.Split('\0')[0]}\0");
        return string.Concat(lines) + "\0";
    }
}
