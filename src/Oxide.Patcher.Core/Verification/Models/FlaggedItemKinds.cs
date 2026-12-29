namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// The values of <see cref="FlaggedItem.ItemKind"/>.
/// </summary>
public static class FlaggedItemKinds
{
    /// <summary>
    /// A hook; <see cref="FlaggedItem.Name"/> is its unique <c>Name</c>.
    /// </summary>
    public const string Hook = "Hook";

    /// <summary>
    /// A modifier; <see cref="FlaggedItem.Name"/> is its <c>Name</c> as stored (the legacy tool writes <c>Type::member</c>).
    /// </summary>
    public const string Modifier = "Modifier";

    /// <summary>
    /// A new field; <see cref="FlaggedItem.Name"/> is <c>Type::FieldName</c>, because a field name alone is not unique in an assembly.
    /// </summary>
    public const string Field = "Field";
}
