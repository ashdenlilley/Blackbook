using System;
using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Tuning;

public enum TuningCheck
{
    Valid,
    UnknownRange,
    OutOfRange,
    OffStep
}

/// <summary>Values the firmware accepts for one setting: either a list of <paramref name="Steps"/>, or a range.</summary>
public sealed record TuningRange(int Min, int Max, int Step, IReadOnlyList<int> Steps, int? DefaultValue)
{
    public bool IsKnown => Steps.Count > 0 || (Max >= Min && (Min != 0 || Max != 0));

    public TuningCheck Check(int value)
    {
        if (!IsKnown)
            return TuningCheck.UnknownRange;

        // Firmware defaults are not always inside, or aligned to, the range the same firmware reports.
        if (value == DefaultValue)
            return TuningCheck.Valid;

        if (Steps.Count > 0)
            return Steps.Contains(value) ? TuningCheck.Valid : TuningCheck.OutOfRange;

        if (value < Min || value > Max)
            return TuningCheck.OutOfRange;

        // Sliders count steps from Min, stored values are rounded to multiples of Step; both are in use.
        var aligned = Step <= 1 || value == Max || value % Step == 0 || ((long)value - Min) % Step == 0;
        return aligned ? TuningCheck.Valid : TuningCheck.OffStep;
    }

    public TuningRange WithOffsets(int minOffset, int maxOffset)
    {
        if (!IsKnown || Steps.Count > 0)
            return this;

        return this with
        {
            Min = (int)Math.Clamp((long)Min + minOffset, 0, int.MaxValue),
            Max = (int)Math.Clamp((long)Max + maxOffset, 0, int.MaxValue)
        };
    }

    public override string ToString() => Steps.Count > 0 ? string.Join(", ", Steps) : $"{Min}..{Max}, step {Step}";
}
