using System;
using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Linux.App;

/// <summary>One kind of tuning and what of it is loaded at each start.</summary>
public sealed class SavedItem(string name, Command save, Command forget) : Observable
{
    private SavedState? _state;

    public string Name { get; } = name;
    public Command Save { get; } = save;
    public Command Forget { get; } = forget;
    public string Label => _state?.Label ?? Name;
    public string Values => _state?.Values ?? "Nothing saved";
    public string? State => _state is { Values: not null, State: { Length: > 0 } state } ? $"{char.ToUpperInvariant(state[0])}{state[1..]}." : null;
    public bool IsSaved => _state?.Values is not null;

    public void Update(SavedState state)
    {
        _state = state;
        Changed(nameof(Label), nameof(Values), nameof(State), nameof(IsSaved));
    }
}

/// <summary>The background service: whether it runs, and which tuning it loads. It is only read here; every change is a command.</summary>
public sealed class ServiceSection : Observable
{
    private ServiceState? _state;

    public IReadOnlyList<SavedItem> Items { get; init; } = [];

    public string State => _state switch
    {
        null => "Reading…",
        { Installed: false } => "Not installed",
        { Running: true, Enabled: true } => "Running, and starts with the laptop",
        { Running: true } => "Running, but does not start with the laptop",
        { Enabled: true } => "NOT running, although it should start with the laptop",
        _ => "NOT running"
    };

    /// <summary>What needs attention, such as tuning that was skipped after a freeze.</summary>
    public string? Note => _state?.Problems is { Count: > 0 } problems ? string.Join(Environment.NewLine, problems) : null;

    public bool CanLoad => _state is { Running: true } state && state.Saved.Any(s => s.Values is not null);

    public void Update(ServiceState state)
    {
        _state = state;
        foreach (var item in Items)
            item.Update(state.Saved.Single(s => s.Name == item.Name));
        Changed(nameof(State), nameof(Note));
    }
}
