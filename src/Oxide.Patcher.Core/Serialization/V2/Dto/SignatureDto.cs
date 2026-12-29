using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2.Dto;

internal sealed class SignatureDto
{
    [JsonPropertyName("exposure")]
    [JsonPropertyOrder(1)]
    public required string Exposure { get; init; }

    [JsonPropertyName("returnType")]
    [JsonPropertyOrder(2)]
    public required string ReturnType { get; init; }

    [JsonPropertyName("name")]
    [JsonPropertyOrder(3)]
    public required string Name { get; init; }

    [JsonPropertyName("parameters")]
    [JsonPropertyOrder(4)]
    public required IReadOnlyList<string> Parameters { get; init; }
}
