using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2.Dto;

internal sealed class LayerHeaderDto
{
    [JsonPropertyName("name")]
    [JsonPropertyOrder(1)]
    public required string Name { get; init; }

    [JsonPropertyName("readOnly")]
    [JsonPropertyOrder(2)]
    public required bool ReadOnly { get; init; }

    [JsonPropertyName("targetBuild")]
    [JsonPropertyOrder(3)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetBuild { get; init; }
}
