using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LenovoLegionToolkit.Tuning;

/// <summary>Results side by side, one column each.</summary>
internal static class ResultTable
{
    /// <summary>Returns every result that has one of the labels, or null after saying what is missing.</summary>
    public static IReadOnlyList<T>? Select<T>(IReadOnlyCollection<T> all, IReadOnlyCollection<string> labels, Func<T, string> label, TextWriter error)
    {
        var unknown = labels.Except(all.Select(label)).ToArray();
        var chosen = all.Where(r => labels.Contains(label(r))).ToArray();
        if (unknown.Length == 0 && chosen.Length >= 2)
            return chosen;

        error.WriteLine((unknown.Length > 0 ? $"No run is labelled {string.Join(", ", unknown)}." : "Only one run has this label; two are needed.")
            + $" Labels: {string.Join(", ", all.Select(label).Distinct())}");
        return null;
    }

    public static void Print<T>(IReadOnlyList<T> results, TextWriter output, params (string Name, Func<T, string> Cell)[] rows)
    {
        var cells = rows.Select(r => results.Select(r.Cell).ToArray()).ToArray();
        var widths = results.Select((_, i) => cells.Max(c => c[i].Length)).ToArray();
        foreach (var (row, line) in rows.Zip(cells))
            output.WriteLine($"{row.Name + ":",-16}{string.Join("  ", line.Select((c, i) => c.PadRight(widths[i])))}".TrimEnd());
    }
}
