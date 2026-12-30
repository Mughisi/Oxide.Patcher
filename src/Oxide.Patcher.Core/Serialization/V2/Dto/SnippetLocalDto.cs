using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2.Dto;

internal sealed class SnippetLocalDto
{
    [JsonPropertyName("name")]
    [JsonPropertyOrder(1)]
    public required string Name { get; init; }

    [JsonPropertyName("index")]
    [JsonPropertyOrder(2)]
    public required int Index { get; init; }

    [JsonPropertyName("type")]
    [JsonPropertyOrder(3)]
    public required string Type { get; init; }

    [JsonPropertyName("field")]
    [JsonPropertyOrder(4)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Field { get; init; }
}
