using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace LenovoLegionToolkit.Tuning;

/// <summary>Results files with one JSON object per line, in the same format on Windows and Linux.</summary>
internal static class JsonLines
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    public static void Append<T>(string path, T value) => File.AppendAllText(path, JsonSerializer.Serialize(value, Options) + "\n");

    /// <param name="kind">What a line holds, for the error message.</param>
    public static IReadOnlyList<T> Load<T>(string path, string kind) => File.ReadAllLines(path)
        .Select((line, index) => (line, number: index + 1))
        .Where(l => !string.IsNullOrWhiteSpace(l.line))
        .Select(l =>
        {
            try
            {
                return JsonSerializer.Deserialize<T>(l.line, Options) ?? throw new JsonException();
            }
            catch (JsonException)
            {
                throw new InvalidDataException($"{path}: line {l.number} is not a {kind}.");
            }
        })
        .ToArray();
}
