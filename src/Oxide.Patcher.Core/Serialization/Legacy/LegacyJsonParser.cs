using System.Text;
using System.Text.Json;

namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// Reads JSON into a <see cref="LegacyJsonValue"/> tree with source offsets. Comments and trailing commas are
/// tolerated, like the legacy Newtonsoft loader tolerated them.
/// </summary>
internal static class LegacyJsonParser
{
    private static readonly JsonReaderOptions _options = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>
    /// Parses <paramref name="utf8"/>; returns null and sets <paramref name="error"/> when the text is not valid JSON.
    /// </summary>
    public static LegacyJsonValue? Parse(ReadOnlySpan<byte> utf8, LegacyLineMap lines, out LegacyJsonError error)
    {
        var reader = new Utf8JsonReader(utf8, _options);
        try
        {
            if (!reader.Read())
            {
                error = new LegacyJsonError("The file contains no JSON.", 1, 1);

                return null;
            }

            var root = ReadValue(ref reader);

            // A second top-level value (or other trailing garbage) throws here.
            if (reader.Read())
            {
                error = At(lines, (int)reader.TokenStartIndex, "Unexpected content after the end of the JSON value.");

                return null;
            }

            error = default;

            return root;
        }
        catch (JsonException ex)
        {
            // JsonException line numbers are 0-based.
            error = ex.LineNumber is { } line && ex.BytePositionInLine is { } column
                ? new LegacyJsonError(Trim(ex.Message), (int)line + 1, (int)column + 1)
                : At(lines, (int)reader.BytesConsumed, Trim(ex.Message));

            return null;
        }
        catch (InvalidOperationException ex)
        {
            // Raised by GetString on invalid UTF-8 or a lone surrogate escape.
            error = At(lines, (int)reader.TokenStartIndex, Trim(ex.Message));

            return null;
        }
    }

    private static LegacyJsonError At(LegacyLineMap lines, int offset, string message)
    {
        var (line, column) = lines.Locate(offset);

        return new LegacyJsonError(message, line, column);
    }

    // System.Text.Json appends "Path: ... | LineNumber: ... | BytePositionInLine: ..." to messages; the position is reported separately.
    private static string Trim(string message)
    {
        var cut = message.IndexOf(" Path:", StringComparison.Ordinal);

        return cut > 0 ? message[..cut] : message;
    }

    private static LegacyJsonValue ReadValue(ref Utf8JsonReader reader)
    {
        var offset = (int)reader.TokenStartIndex;
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                return ReadObject(ref reader, offset);
            case JsonTokenType.StartArray:
                return ReadArray(ref reader, offset);
            case JsonTokenType.String:
                return new LegacyJsonValue(LegacyJsonKind.String, offset) { Text = reader.GetString() };
            case JsonTokenType.Number:
                return new LegacyJsonValue(LegacyJsonKind.Number, offset) { Text = Encoding.UTF8.GetString(reader.ValueSpan) };
            case JsonTokenType.True:
                return new LegacyJsonValue(LegacyJsonKind.True, offset);
            case JsonTokenType.False:
                return new LegacyJsonValue(LegacyJsonKind.False, offset);
            default:
                return new LegacyJsonValue(LegacyJsonKind.Null, offset);
        }
    }

    private static LegacyJsonValue ReadObject(ref Utf8JsonReader reader, int offset)
    {
        var value = new LegacyJsonValue(LegacyJsonKind.Object, offset);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString() ?? string.Empty;
            reader.Read();
            value.Properties.Add(new KeyValuePair<string, LegacyJsonValue>(name, ReadValue(ref reader)));
        }

        return value;
    }

    private static LegacyJsonValue ReadArray(ref Utf8JsonReader reader, int offset)
    {
        var value = new LegacyJsonValue(LegacyJsonKind.Array, offset);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            value.Items.Add(ReadValue(ref reader));
        }

        return value;
    }
}
