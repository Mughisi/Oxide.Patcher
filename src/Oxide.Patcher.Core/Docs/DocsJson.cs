using System.Text.Json;
using Oxide.Patcher.Docs.Models;

namespace Oxide.Patcher.Docs;

/// <summary>
/// Reads and writes <c>docs.json</c>. Writing is deterministic: two space indentation, LF line endings, UTF-8 without a byte order mark, no null properties.
/// </summary>
public static class DocsJson

{
    /// <summary>
    /// Serialises documentation.
    /// </summary>
    /// <param name="data">The documentation.</param>
    /// <returns>The UTF-8 bytes of the file. Characters such as <c>&lt;</c> and <c>&gt;</c> of <c>List&lt;T&gt;</c> are written as they are; JSON needs no more escaping than quotes, backslashes and control characters.</returns>
    public static byte[] Serialize(DocsData data)
    {
        ArgumentNullException.ThrowIfNull(data);

        return JsonSerializer.SerializeToUtf8Bytes(data, DocsJsonContext.Deterministic.DocsData);
    }

    /// <summary>
    /// Reads a <c>docs.json</c> file, one written by this tool or by the legacy tool.
    /// </summary>
    /// <param name="utf8Json">The UTF-8 bytes of the file; a byte order mark is accepted.</param>
    /// <returns>The documentation, or null when the file is not a documentation file (invalid JSON, or null).</returns>
    public static DocsData? Deserialize(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            return JsonSerializer.Deserialize(utf8Json, DocsJsonContext.Deterministic.DocsData);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
