namespace Oxide.Patcher.Models;

/// <summary>
/// A hook that injects a call to <c>Interface.CallHook</c> at one point in a method.
/// </summary>
/// <inheritdoc cref="HookDefinition" path="/param"/>
public sealed record SimpleHook(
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

    /// <summary>
    /// What to do with the injected call's result.
    /// </summary>
    public ReturnBehavior ReturnBehavior { get; init; } = ReturnBehavior.Continue;

    /// <summary>
    /// Which arguments to pass to the injected call.
    /// </summary>
    public ArgumentBehavior ArgumentBehavior { get; init; } = ArgumentBehavior.None;

    /// <summary>
    /// Argument string used by the <c>UseArgumentString</c> behaviours.
    /// </summary>
    public string? ArgumentString { get; init; }

    /// <summary>
    /// Deprecation notice, when the hook is deprecated.
    /// </summary>
    public Deprecation? Deprecation { get; init; }
}
