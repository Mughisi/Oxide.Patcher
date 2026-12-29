using System.Text.Json;
using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2;

/// <summary>
/// Writes a text that may span lines: a text without a line feed is a JSON string, any other text is an array of its
/// lines (split on <c>\n</c> only, so a <c>\r</c> stays with its line and the text round-trips verbatim).
/// Reading is done by <see cref="OpjV2Reader"/>, which reports positions for bad values.
/// </summary>
internal sealed class TextLinesConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException("Layer files are read by OpjV2Reader.");

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        if (!value.Contains('\n', StringComparison.Ordinal))
        {
            writer.WriteStringValue(value);

            return;
        }

        writer.WriteStartArray();
        foreach (var line in value.Split('\n'))
        {
            writer.WriteStringValue(line);
        }

        writer.WriteEndArray();
    }
}
