using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace LenovoLegionToolkit.Linux.App;

/// <summary>Variable refresh rate on the Power page. Its command runs as the user, without a password.</summary>
public sealed class VrrSection : Observable
{
    private readonly Func<VrrReading> _read;
    private VrrReading? _reading;

    /// <param name="change">Makes a command from its title, its arguments and the condition for it.</param>
    public VrrSection(Func<VrrReading> read, Func<string, Func<string[]>, Func<bool>, Command> change, Func<Action, Command> local)
    {
        _read = read;
        ReadAgain = local(() => _ = ReadAsync());
        Choices = [Choose(Vrr.Never, "Never"), Choose(Vrr.Automatic, "Automatic"), Choose(Vrr.Always, "Always")];

        Choice Choose(string policy, string label) => new(policy, label, change($"Variable refresh rate: {policy}", () => ["vrr", policy], () => CanChoose));
    }

    public IReadOnlyList<Choice> Choices { get; }
    public Command ReadAgain { get; }

    public bool CanChoose => _reading?.Screen is { IsSupported: true, Policy: not null };

    public string State => _reading switch
    {
        null => "Reading…",
        { Screen: { IsSupported: true, Policy: null } screen } => $"The built-in screen runs at {screen.RateText}. The current policy is unknown.",
        { Screen: { IsSupported: true } screen } => $"The built-in screen runs at up to {screen.RateText}.",
        { Screen: { } screen } => $"The built-in screen runs at {screen.RateText}. Not supported: KWin reports that the screen or its driver does not offer it.",
        { Problem: var problem } => problem!
    };

    public string? Note => _reading?.Screen?.RateNote;

    public async Task ReadAsync()
    {
        _reading = await Task.Run(_read);
        foreach (var choice in Choices)
        {
            choice.IsActive = choice.Value == _reading.Screen?.Policy;
            choice.Select.Refresh();
        }

        Changed(nameof(State), nameof(Note), nameof(CanChoose));
    }
}
