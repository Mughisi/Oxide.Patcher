using System.Collections.Immutable;
using System.Text.Json;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Serialization;

/// <summary>
/// Facts about the <c>.opj</c> file format that both the reader and the writer rely on.
/// </summary>
internal static class OpjSchema
{
    /// <summary>
    /// The schema version written into every layer file.
    /// </summary>
    public const int CurrentLayerSchema = 2;

    /// <summary>
    /// The schema version written into every project file.
    /// </summary>
    public const int CurrentProjectSchema = 1;

    /// <summary>
    /// The explicit hook discriminator table: the value of a hook's <c>"type"</c> and the record it stands for.
    /// Nothing is discovered by reflection, so adding a hook kind means adding a row here.
    /// </summary>
    private static readonly ImmutableArray<(string Name, Type ClrType)> _hookKinds =
    [
        ("Simple", typeof(SimpleHook)),
        ("Modify", typeof(ModifyHook)),
        ("InitOxide", typeof(InitOxideHook)),
        ("CSharp", typeof(CSharpHook))
    ];

    private static readonly JsonReaderOptions _readerOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>
    /// The discriminator written for <paramref name="hook"/>.
    /// </summary>
    public static string HookKindName(HookDefinition hook)
    {
        var type = hook.GetType();
        foreach (var (name, clrType) in _hookKinds)
        {
            if (clrType == type)
            {
                return name;
            }
        }

        throw new InvalidOperationException($"The hook type {type.Name} has no entry in the .opj hook type table.");
    }

    /// <summary>
    /// The record for a discriminator (compared ignoring case), or null when it is unknown.
    /// </summary>
    public static Type? HookKindType(string name)
    {
        foreach (var (kindName, clrType) in _hookKinds)
        {
            if (string.Equals(kindName, name, StringComparison.OrdinalIgnoreCase))
            {
                return clrType;
            }
        }

        return null;
    }

    /// <summary>
    /// Finds the top-level <c>"schema"</c> number of a file without building a tree.
    /// </summary>
    /// <param name="utf8Json">The file contents; a leading UTF-8 byte order mark is ignored.</param>
    /// <returns>
    /// The schema version; null when the file has no <c>schema</c> property (a legacy v1 file) or is not JSON at all,
    /// so that the legacy reader reports the damage; 0 when <c>schema</c> is present but is not an integer.
    /// </returns>
    public static int? Detect(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.StartsWith("\uFEFF"u8))
        {
            utf8Json = utf8Json[3..];
        }

        var reader = new Utf8JsonReader(utf8Json, _readerOptions);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isSchema = reader.ValueTextEquals("schema"u8) || string.Equals(reader.GetString(), "schema", StringComparison.OrdinalIgnoreCase);
                reader.Read();
                if (isSchema)
                {
                    return reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var version) ? version : 0;
                }

                reader.Skip();
            }
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        return null;
    }
}
