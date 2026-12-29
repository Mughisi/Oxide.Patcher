using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2.Dto;

// The write side of the .opj v2 and .opproj formats. Property order (JsonPropertyOrder) IS the key order of the files;
// optional values are null (and then omitted) or, for the "only when true" flags, a bool? that is set to true or null.
// Reading goes through OpjV2Reader instead.

internal sealed class LayerFileDto
{
    [JsonPropertyName("schema")]
    [JsonPropertyOrder(1)]
    public required int Schema { get; init; }

    [JsonPropertyName("layer")]
    [JsonPropertyOrder(2)]
    public required LayerHeaderDto Layer { get; init; }

    [JsonPropertyName("manifests")]
    [JsonPropertyOrder(3)]
    public required IReadOnlyList<ManifestDto> Manifests { get; init; }
}
