using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2.Dto;

internal sealed class ProjectFileDto
{
    [JsonPropertyName("schema")]
    [JsonPropertyOrder(1)]
    public required int Schema { get; init; }

    [JsonPropertyName("name")]
    [JsonPropertyOrder(2)]
    public required string Name { get; init; }

    [JsonPropertyName("targetDirectory")]
    [JsonPropertyOrder(3)]
    public required string TargetDirectory { get; init; }

    [JsonPropertyName("oxideCore")]
    [JsonPropertyOrder(4)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OxideCore { get; init; }

    [JsonPropertyName("verifyWhenPatching")]
    [JsonPropertyOrder(5)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? VerifyWhenPatching { get; init; }

    [JsonPropertyName("layers")]
    [JsonPropertyOrder(6)]
    public required IReadOnlyList<ProjectLayerDto> Layers { get; init; }
}
