using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Oxide.Patcher.Serialization.V2.Dto;

namespace Oxide.Patcher.Serialization.V2;

/// <summary>
/// Source generated serialisation metadata for the file formats. <see cref="Deterministic"/> is the only instance used for writing: two space indentation,
/// LF line endings, UTF-8 text escaped only where JSON requires it. Runtimes with other Unicode versions can escape some code points differently.
/// </summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(LayerFileDto))]
[JsonSerializable(typeof(ProjectFileDto))]
internal sealed partial class OpjJsonContext : JsonSerializerContext
{
    /// <summary>
    /// The context every writer uses.
    /// </summary>
    public static OpjJsonContext Deterministic { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        IndentCharacter = ' ',
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}
