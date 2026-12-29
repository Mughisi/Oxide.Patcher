namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// Why verification flagged a hook, modifier or new field.
/// </summary>
public enum FlagKind
{
    /// <summary>
    /// The method a hook (or modifier) targets no longer exists: no method of that name is left on the type.
    /// </summary>
    MethodRemoved,

    /// <summary>
    /// The target still exists by name but no longer matches the stored signature: its exposure or parameter types changed, several
    /// methods now match, or (for a field, property or new field) the member is gone, has another exposure, or its name is now taken.
    /// A change of the return type alone is not a flag: such a hook still resolves and is reported as information.
    /// </summary>
    SignatureChanged,

    /// <summary>
    /// The body of the hooked method differs from the one the stored hash was made from.
    /// </summary>
    BodyChanged,

    /// <summary>
    /// The instruction a hook is anchored on is no longer where it was (set by re-anchoring, not by the verifier).
    /// </summary>
    AnchorChanged,

    /// <summary>
    /// The assembly the item belongs to is not in the input folder any more.
    /// </summary>
    AssemblyMissing,

    /// <summary>
    /// The type the item targets is no longer in its assembly.
    /// </summary>
    TypeRemoved,
}
