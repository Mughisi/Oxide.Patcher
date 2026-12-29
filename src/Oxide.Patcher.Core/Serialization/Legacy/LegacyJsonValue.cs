namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// A JSON value that remembers where in the source it started, so problems can be reported with line and column.
/// </summary>
internal sealed class LegacyJsonValue(LegacyJsonKind kind, int offset)
{
    public LegacyJsonKind Kind { get; } = kind;

    /// <summary>
    /// Byte offset of the first character of the value in the (BOM-less) input.
    /// </summary>
    public int Offset { get; } = offset;

    /// <summary>
    /// The string value, or the raw text of a number.
    /// </summary>
    public string? Text { get; init; }

    public List<KeyValuePair<string, LegacyJsonValue>> Properties { get; } = [];

    public List<LegacyJsonValue> Items { get; } = [];

    public bool IsNull => Kind == LegacyJsonKind.Null;

    /// <summary>
    /// Finds a property by name ignoring case, like the legacy Newtonsoft loader. Like Newtonsoft, the last
    /// of several same-named properties wins.
    /// </summary>
    public LegacyJsonValue? Find(string name)
    {
        LegacyJsonValue? found = null;
        foreach (var property in Properties)
        {
            if (string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                found = property.Value;
            }
        }

        return found;
    }
}
