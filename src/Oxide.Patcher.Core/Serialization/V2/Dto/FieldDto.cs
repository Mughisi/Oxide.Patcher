using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2.Dto;

internal sealed class FieldDto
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

    [JsonPropertyName("fieldType")]
    [JsonPropertyOrder(4)]
    public required string FieldType { get; init; }

    [JsonPropertyName("flagged")]
    [JsonPropertyOrder(5)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Flagged { get; init; }

    [JsonPropertyName("flagReason")]
    [JsonPropertyOrder(6)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(TextLinesConverter))]
    public string? FlagReason { get; init; }
}
