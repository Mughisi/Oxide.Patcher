using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2.Dto;

internal sealed class ModifierDto
{
    [JsonPropertyName("name")]
    [JsonPropertyOrder(1)]
    public required string Name { get; init; }

    [JsonPropertyName("assemblyName")]
    [JsonPropertyOrder(2)]
    public required string AssemblyName { get; init; }

    [JsonPropertyName("typeName")]
    [JsonPropertyOrder(3)]
    public required string TypeName { get; init; }

    [JsonPropertyName("type")]
    [JsonPropertyOrder(4)]
    public required string Type { get; init; }

    [JsonPropertyName("targetExposure")]
    [JsonPropertyOrder(5)]
    public required IReadOnlyList<int> TargetExposure { get; init; }

    [JsonPropertyName("signature")]
    [JsonPropertyOrder(6)]
    public required ModifierSignatureDto Signature { get; init; }

    [JsonPropertyName("msilHash")]
    [JsonPropertyOrder(7)]
    public required string MsilHash { get; init; }

    [JsonPropertyName("flagged")]
    [JsonPropertyOrder(8)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Flagged { get; init; }

    [JsonPropertyName("flagReason")]
    [JsonPropertyOrder(9)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(TextLinesConverter))]
    public string? FlagReason { get; init; }
}
