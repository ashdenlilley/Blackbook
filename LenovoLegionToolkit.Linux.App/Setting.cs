using System;
using System.Collections.Generic;
using System.Globalization;

namespace LenovoLegionToolkit.Linux.App;

/// <summary>One of a few fixed choices. Only a value that was read back marks it as active.</summary>
public sealed class Choice(string value, string label, Command select) : Observable
{
    private bool _isActive;

    public string Value { get; } = value;
    public string Label { get; } = label;
    public Command Select { get; } = select;

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (Set(ref _isActive, value))
                Changed(nameof(Description));
        }
    }

    public string Description => IsActive ? $"{Label}, active" : Label;
}

/// <summary>A number that can be edited. <see cref="Current"/> is what was read back, <see cref="Wanted"/> what the user asks for.</summary>
public sealed class Setting(string name, string label, string unit = "") : Observable
{
    private readonly string _unit = unit.Length > 0 ? " " + unit : "";
    private Reading _reading = new(null);
    private decimal? _wanted;
    private bool _edited;

    public event Action? Edited;

    /// <summary>The name on the command line.</summary>
    public string Name { get; } = name;
    public string Label { get; } = label;
    public string Unit { get; } = unit;

    /// <summary>Shown where the kernel's own name helps to recognise the setting.</summary>
    public string? Detail { get; init; }

    /// <summary>False when the driver takes the setting but cannot report it, so that the value is only the last one set.</summary>
    public bool CanBeConfirmed { get; init; } = true;

    public int? Current => _reading.Value;
    public decimal Minimum => _reading.Min ?? int.MinValue;
    public decimal Maximum => _reading.Max ?? int.MaxValue;
    public decimal Step => Math.Max(_reading.Step ?? 1, 1);
    public int? Default => _reading.Default is { } d && d >= Minimum && d <= Maximum ? d : null;

    public double SliderMinimum => (double)Minimum;
    public double SliderMaximum => (double)Maximum;
    public double SliderStep => (double)Step;
    public double SliderPage => (double)Math.Max(Step, Math.Round((Maximum - Minimum) / 10 / Step) * Step);

    /// <summary>A slider always points at a value, so it needs a real one.</summary>
    public bool HasSlider => Current is not null && _reading is { Min: { } min, Max: { } max } && max > min;

    public double SliderValue
    {
        get => (double)(_wanted ?? Current ?? 0);
        set
        {
            if (HasSlider)
                Wanted = (decimal)Math.Round(value);
        }
    }

    public decimal? Wanted
    {
        get => _wanted;
        set
        {
            if (_wanted == value)
                return;
            _wanted = value;
            _edited = value is not null && value != Current;
            ChangedAll();
            Edited?.Invoke();
        }
    }

    public bool IsEdited => _edited;

    public string State
    {
        get
        {
            var parts = new List<string>
            {
                (Current, CanBeConfirmed) switch
                {
                    ({ } current, true) => $"Now {Text(current)}",
                    (null, true) => "Now not reported",
                    ({ } current, false) => $"Last set to {Text(current)}, not confirmed",
                    (null, false) => "Not known"
                }
            };
            if (_reading is { Min: { } min, Max: { } max })
                parts.Add($"{Text(min)} to {Text(max)}" + (Step > 1 ? $" in steps of {Step}" : ""));
            if (_reading.Default is { } value)
                parts.Add($"default {Text(value)}");
            return string.Join("  ·  ", parts);
        }
    }

    /// <summary>An edit survives a new reading until the reading matches it.</summary>
    public void Update(Reading reading)
    {
        if (_reading == reading && (_edited || _wanted == reading.Value))
            return;
        _reading = reading;
        if (!_edited || _wanted == reading.Value)
        {
            _edited = false;
            _wanted = reading.Value;
        }

        ChangedAll();
        Edited?.Invoke();
    }

    public void Discard()
    {
        _edited = false;
        _wanted = Current;
        ChangedAll();
        Edited?.Invoke();
    }

    public string Argument => string.Create(CultureInfo.InvariantCulture, $"{Name}={Wanted:0}");

    private string Text(int value) => value.ToString(CultureInfo.InvariantCulture).Replace('-', '\u2212') + _unit;

    // The range first: a slider cuts its value to the range that it knows.
    private void ChangedAll() => Changed(nameof(Current), nameof(Minimum), nameof(Maximum), nameof(Step),
        nameof(SliderMinimum), nameof(SliderMaximum), nameof(SliderStep), nameof(SliderPage), nameof(HasSlider),
        nameof(Wanted), nameof(SliderValue), nameof(IsEdited), nameof(State));
}
