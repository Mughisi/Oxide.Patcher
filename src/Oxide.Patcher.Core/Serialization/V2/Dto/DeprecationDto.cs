using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2.Dto;

internal sealed class DeprecationDto
{
    [JsonPropertyName("replacementHook")]
    [JsonPropertyOrder(1)]
    public required string ReplacementHook { get; init; }

    [JsonPropertyName("removalDate")]
    [JsonPropertyOrder(2)]
    public required string RemovalDate { get; init; }
}
