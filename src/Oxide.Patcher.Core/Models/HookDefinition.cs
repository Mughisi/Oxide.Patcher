namespace Oxide.Patcher.Models;

/// <summary>
/// Common data of every hook kind. Derived records add the kind-specific properties.
/// </summary>
/// <param name="Id">Hook identity, see <see cref="HookId.From"/>.</param>
/// <param name="Name">The unique hook name; what <paramref name="BaseHookName"/> refers to.</param>
/// <param name="HookName">The name of the Oxide hook call (not unique).</param>
/// <param name="Description">Free text description.</param>
/// <param name="Category">Free text category.</param>
/// <param name="AssemblyName">Assembly the hook targets.</param>
/// <param name="TypeName">Target type, nested types written <c>Outer/Inner</c>.</param>
/// <param name="Signature">Signature of the target method.</param>
/// <param name="MsilHash">Hash of the target method body when the hook was made.</param>
/// <param name="Flagged">True when the game update changed the target and the hook needs review.</param>
/// <param name="FlagReason">Why the hook is flagged.</param>
/// <param name="BaseHookName">Name of the hook this one was cloned from, when it is a clone.</param>
/// <param name="Order">Application order among hooks of the same layer.</param>
/// <param name="ContextFingerprint">Fingerprint of the instructions around the injection point, used to re-anchor.</param>
/// <param name="Disabled">When true in a higher layer, removes the same-key hook of a lower layer.</param>
public abstract record HookDefinition(
    HookId Id,
    string Name,
    string HookName,
    string? Description,
    string? Category,
    string AssemblyName,
    string TypeName,
    MethodSignature Signature,
    string MsilHash,
    bool Flagged,
    string? FlagReason,
    string? BaseHookName,
    int Order,
    string? ContextFingerprint,
    bool Disabled = false);
