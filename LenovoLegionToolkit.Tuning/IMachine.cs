namespace LenovoLegionToolkit.Tuning;

/// <summary>What a timed test reads while the command runs. Null means that the system reports nothing usable.</summary>
public interface IMachine
{
    /// <summary>Where the temperature comes from, or null when there is none; <see cref="SensorProblem"/> then says why.</summary>
    string? Sensor { get; }
    string? SensorProblem { get; }

    double? ReadCelsius();
    bool? ReadOnAc();

    /// <summary>One of the names that Linux uses, also on Windows, so that files from both can be compared.</summary>
    string? ReadPowerMode();
}
