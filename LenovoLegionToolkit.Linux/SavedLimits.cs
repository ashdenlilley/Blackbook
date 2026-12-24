using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Linux;

/// <summary>Saved power limits against what the firmware offers now.</summary>
/// <param name="Usable">The limits that pass every check, with their saved values.</param>
/// <param name="Refusals">Why the others are left out; a value is never adjusted.</param>
public sealed record SavedLimits(IReadOnlyList<(PowerLimit Limit, int Value)> Usable, IReadOnlyList<string> Refusals)
{
    public static SavedLimits Check(Sysfs sysfs, IReadOnlyList<KeyValuePair<string, int>> saved)
    {
        var limits = PowerLimit.FindAll(sysfs);
        var usable = new List<(PowerLimit, int)>();
        var refusals = new List<string>();
        foreach (var (name, value) in saved)
        {
            if (limits.FirstOrDefault(l => l.Name == name) is not { } limit)
                refusals.Add($"{name}: not offered now");
            else if (limit.Refusal(value) is { } refusal)
                refusals.Add(refusal);
            else if (limit.Current is null)
                refusals.Add($"{name}: the current value cannot be read, so it could not be restored");
            else
                usable.Add((limit, value));
        }

        return new(usable, refusals);
    }

    public IReadOnlyList<Change> Changes(Sysfs sysfs) =>
        Usable.Where(u => u.Limit.Current != u.Value).Select(u => u.Limit.Set(sysfs, u.Value)).ToArray();

    /// <summary>What is active now, as far as it could be loaded again.</summary>
    public static IReadOnlyList<KeyValuePair<string, int>> ReadForSaving(Sysfs sysfs, ICollection<string> leftOut)
    {
        var limits = PowerLimit.FindAll(sysfs);
        if (limits.Count == 0)
            throw new CommandException($"Power limits are {PowerLimit.Unavailable}.");
        if (PowerMode.Find(sysfs)?.Current != PowerMode.Custom)
            throw new CommandException("Power limits only work in the \"custom\" power mode, and it is not active now.");

        var values = new List<KeyValuePair<string, int>>();
        foreach (var limit in limits)
        {
            if (limit.Current is not ({ } current and >= int.MinValue and <= int.MaxValue))
                leftOut.Add($"{limit.Name}: the current value cannot be read");
            else if (limit.Refusal((int)current) is { } refusal)
                leftOut.Add(refusal);
            else
                values.Add(new(limit.Name, (int)current));
        }

        return values.Count > 0 ? values : throw new CommandException($"No limit can be saved: {string.Join("; ", leftOut)}.");
    }
}
