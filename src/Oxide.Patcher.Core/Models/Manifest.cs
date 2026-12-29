using System.Collections.Immutable;

namespace Oxide.Patcher.Models;

/// <summary>
/// Everything one layer defines for one assembly. Equality compares the arrays element by element.
/// </summary>
/// <param name="AssemblyName">The assembly file name.</param>
/// <param name="Hooks">The hooks.</param>
/// <param name="Modifiers">The modifiers.</param>
/// <param name="Fields">The new fields.</param>
public sealed record Manifest(
    string AssemblyName,
    ImmutableArray<HookDefinition> Hooks,
    ImmutableArray<ModifierDefinition> Modifiers,
    ImmutableArray<NewField> Fields)
{
    /// <inheritdoc />
    public bool Equals(Manifest? other) =>
        other is not null
        && AssemblyName == other.AssemblyName
        && SequenceEquality.Equal(Hooks, other.Hooks)
        && SequenceEquality.Equal(Modifiers, other.Modifiers)
        && SequenceEquality.Equal(Fields, other.Fields);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(AssemblyName);
        SequenceEquality.AddTo(ref hash, Hooks);
        SequenceEquality.AddTo(ref hash, Modifiers);
        SequenceEquality.AddTo(ref hash, Fields);

        return hash.ToHashCode();
    }
}
