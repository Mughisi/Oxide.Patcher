using System.Collections.Immutable;

namespace Oxide.Patcher.Models;

/// <summary>
/// A hook that removes and inserts raw instructions in a method.
/// </summary>
/// <inheritdoc cref="HookDefinition" path="/param"/>
public sealed record ModifyHook(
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
    /// Instruction index to modify at.
    /// </summary>
    public required int InjectionIndex { get; init; }

    /// <summary>
    /// What <see cref="InjectionIndex"/> counts against.
    /// </summary>
    public IndexBase IndexBase { get; init; } = IndexBase.Modified;

    /// <summary>
    /// Number of instructions removed at <see cref="InjectionIndex"/> before inserting.
    /// </summary>
    public int RemoveCount { get; init; }

    /// <summary>
    /// The instructions to insert.
    /// </summary>
    public ImmutableArray<InstructionData> Instructions { get; init; } = [];

    /// <summary>
    /// Replacement for the arguments of the injected instructions, when set.
    /// </summary>
    public string? ArgumentOverride { get; init; }

    /// <summary>
    /// Equality includes the run-time type (through the base record) and compares <see cref="Instructions"/> element by element.
    /// </summary>
    /// <param name="other">The hook to compare with.</param>
    /// <returns>True when both hooks hold the same data.</returns>
    public bool Equals(ModifyHook? other) =>
        other is not null
        && base.Equals(other)
        && InjectionIndex == other.InjectionIndex
        && IndexBase == other.IndexBase
        && RemoveCount == other.RemoveCount
        && ArgumentOverride == other.ArgumentOverride
        && SequenceEquality.Equal(Instructions, other.Instructions);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(base.GetHashCode());
        hash.Add(InjectionIndex);
        hash.Add(IndexBase);
        hash.Add(RemoveCount);
        hash.Add(ArgumentOverride);
        SequenceEquality.AddTo(ref hash, Instructions);

        return hash.ToHashCode();
    }
}
