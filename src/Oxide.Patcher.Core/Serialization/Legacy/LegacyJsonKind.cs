namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// Kind of a <see cref="LegacyJsonValue"/>.
/// </summary>
internal enum LegacyJsonKind
{
    Object,
    Array,
    String,
    Number,
    True,
    False,
    Null
}
