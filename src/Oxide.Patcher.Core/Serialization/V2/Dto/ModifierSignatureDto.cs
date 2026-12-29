using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2.Dto;

internal sealed class ModifierSignatureDto
{
    [JsonPropertyName("exposure")]
    [JsonPropertyOrder(1)]
    public required IReadOnlyList<int> Exposure { get; init; }

    [JsonPropertyName("name")]
    [JsonPropertyOrder(2)]
    public required string Name { get; init; }

    [JsonPropertyName("fullTypeName")]
    [JsonPropertyOrder(3)]
    public required string FullTypeName { get; init; }

    [JsonPropertyName("parameters")]
    [JsonPropertyOrder(4)]
    public required IReadOnlyList<string> Parameters { get; init; }
}
