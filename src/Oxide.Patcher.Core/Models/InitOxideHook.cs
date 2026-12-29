namespace Oxide.Patcher.Models;

/// <summary>
/// A hook that injects the Oxide initialisation call.
/// </summary>
/// <inheritdoc cref="HookDefinition" path="/param"/>
public sealed record InitOxideHook(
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
    bool Disabled = false)
    : HookDefinition(Id, Name, HookName, Description, Category, AssemblyName, TypeName, Signature, MsilHash,
        Flagged, FlagReason, BaseHookName, Order, ContextFingerprint, Disabled)
{
    /// <summary>
    /// Instruction index to inject at.
    /// </summary>
    public required int InjectionIndex { get; init; }

    /// <summary>
    /// What <see cref="InjectionIndex"/> counts against.
    /// </summary>
    public IndexBase IndexBase { get; init; } = IndexBase.Modified;
}
