using System.Collections.Immutable;

namespace Oxide.Patcher.Models;

/// <summary>
/// A hook that compiles C# source into a method.
/// </summary>
/// <inheritdoc cref="HookDefinition" path="/param"/>
public sealed record CSharpHook(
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
    /// Instruction index the code goes at, counted in the method body as earlier hooks leave it.
    /// </summary>
    public required int InjectionIndex { get; init; }

    /// <summary>
    /// Where the code goes.
    /// </summary>
    public CSharpHookMode Mode { get; init; }

    /// <summary>
    /// Number of instructions <see cref="CSharpHookMode.Replace"/> replaces from <see cref="InjectionIndex"/> on.
    /// </summary>
    public int ReplaceCount { get; init; }

    /// <summary>
    /// The C# code, one entry per line.
    /// </summary>
    public ImmutableArray<string> Source { get; init; } = [];

    /// <summary>
    /// Namespaces the code is compiled with.
    /// </summary>
    public ImmutableArray<string> Usings { get; init; } = [];

    /// <summary>
    /// The locals of the method that the code uses.
    /// </summary>
    public ImmutableArray<SnippetLocal> Locals { get; init; } = [];

    /// <summary>
    /// Equality includes the run-time type (through the base record) and compares <see cref="Source"/>, <see cref="Usings"/> and <see cref="Locals"/> element by element.
    /// </summary>
    /// <param name="other">The hook to compare with.</param>
    /// <returns>True when both hooks hold the same data.</returns>
    public bool Equals(CSharpHook? other) =>
        other is not null
        && base.Equals(other)
        && InjectionIndex == other.InjectionIndex
        && Mode == other.Mode
        && ReplaceCount == other.ReplaceCount
        && SequenceEquality.Equal(Source, other.Source)
        && SequenceEquality.Equal(Usings, other.Usings)
        && SequenceEquality.Equal(Locals, other.Locals);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(base.GetHashCode());
        hash.Add(InjectionIndex);
        hash.Add(Mode);
        hash.Add(ReplaceCount);
        SequenceEquality.AddTo(ref hash, Source);
        SequenceEquality.AddTo(ref hash, Usings);
        SequenceEquality.AddTo(ref hash, Locals);

        return hash.ToHashCode();
    }
}
