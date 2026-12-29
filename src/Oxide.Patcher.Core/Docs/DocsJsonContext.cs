using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Oxide.Patcher.Docs.Models;

namespace Oxide.Patcher.Docs;

/// <summary>
/// Source generated serialisation metadata of the documentation file.
/// </summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(DocsData))]
internal sealed partial class DocsJsonContext : JsonSerializerContext
{
    /// <summary>
    /// The context every writer and reader uses.
    /// </summary>
    public static DocsJsonContext Deterministic { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        IndentCharacter = ' ',
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    });
}
