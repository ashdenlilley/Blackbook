using System;
using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Linux.App;

public sealed record AutoChoice(string Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>The automatic power modes. What was read back and what the user chose but did not apply yet are kept apart.</summary>
public sealed class AutoSection : Observable
{
    private AutoState? _state;
    private AutoChoice? _battery;
    private AutoChoice? _mains;
    private bool _edited;

    public event Action? Edited;

    public IReadOnlyList<AutoChoice> Choices { get; private set; } = [];
    public bool HasChoices => Choices.Count > 0;
    public bool IsOn => _state is { IsOn: true };
    public string TurnOnText => IsOn ? "Apply" : "Turn on";
    public bool IsEdited => IsOn && _edited;
    public bool CanTurnOn => _battery is not null && _mains is not null && _state is { } s && (!s.IsOn || _edited || s.Problem is not null);
    public string[] Arguments => ["auto", "on", $"battery={_battery!.Value}", $"mains={_mains!.Value}"];

    public string State => _state switch
    {
        null => "Reading…",
        { IsOn: false } => "Off",
        { Settings: { } settings } => $"On: {Label(settings.Battery)} on battery, {Label(settings.Mains)} on mains",
        _ => "On"
    };

    public string? Note => _state is not { IsOn: true } state ? null
        : string.Join(Environment.NewLine, new[] { state.Problem, state.Warning }.OfType<string>()) is { Length: > 0 } note ? note : null;

    public AutoChoice? Battery { get => _battery; set => Choose(ref _battery, value); }
    public AutoChoice? Mains { get => _mains; set => Choose(ref _mains, value); }

    /// <param name="modes">All modes that the laptop offers.</param>
    /// <param name="label">How the window names a mode.</param>
    public void Update(AutoState state, IReadOnlyList<string> modes, Func<string, string> label)
    {
        var choices = AutoMode.Choices(modes, state.LimitsSaved || state.Settings is { } s && (s.Battery == PowerMode.Custom || s.Mains == PowerMode.Custom)).Select(m => new AutoChoice(m, label(m))).ToArray();
        if (!Choices.SequenceEqual(choices))
        {
            Choices = choices;
            _edited = false;
            Changed(nameof(Choices), nameof(HasChoices));
        }

        // A choice that was not applied survives a new reading, unless that reading brings other settings.
        if (!_edited || (_state is not null && _state.Settings != state.Settings))
        {
            var settings = state.Settings ?? AutoMode.Defaults(modes);
            _battery = Choices.FirstOrDefault(c => c.Value == settings.Battery);
            _mains = Choices.FirstOrDefault(c => c.Value == settings.Mains);
            _edited = false;
        }

        _state = state;
        ChangedAll();
    }

    private void Choose(ref AutoChoice? field, AutoChoice? value)
    {
        // The list box clears its choice while its list changes.
        if (value is null || value == field)
            return;
        field = value;
        _edited = _state?.Settings is not { } s || s.Battery != _battery?.Value || s.Mains != _mains?.Value;
        ChangedAll();
        Edited?.Invoke();
    }

    private string Label(string mode) => Choices.FirstOrDefault(c => c.Value == mode)?.Label ?? mode;

    private void ChangedAll() => Changed(nameof(Battery), nameof(Mains), nameof(IsOn), nameof(TurnOnText), nameof(IsEdited), nameof(State), nameof(Note));
}
