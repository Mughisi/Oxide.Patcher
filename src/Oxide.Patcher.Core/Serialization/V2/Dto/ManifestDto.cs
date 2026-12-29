using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2.Dto;

internal sealed class ManifestDto
{
    [JsonPropertyName("assemblyName")]
    [JsonPropertyOrder(1)]
    public required string AssemblyName { get; init; }

    [JsonPropertyName("hooks")]
    [JsonPropertyOrder(2)]
    public required IReadOnlyList<HookDto> Hooks { get; init; }

    [JsonPropertyName("modifiers")]
    [JsonPropertyOrder(3)]
    public required IReadOnlyList<ModifierDto> Modifiers { get; init; }

    [JsonPropertyName("fields")]
    [JsonPropertyOrder(4)]
    public required IReadOnlyList<FieldDto> Fields { get; init; }
}
