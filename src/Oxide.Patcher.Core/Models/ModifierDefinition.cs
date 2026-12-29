using System.Collections.Immutable;

namespace Oxide.Patcher.Models;

/// <summary>
/// A change to the exposure of a field, method, property or type. Equality compares <see cref="TargetExposure"/> element by element.
/// </summary>
/// <param name="Name">The modifier name.</param>
/// <param name="AssemblyName">Assembly the target is in.</param>
/// <param name="TypeName">Target type, nested types written <c>Outer/Inner</c>.</param>
/// <param name="Type">Kind of target.</param>
/// <param name="TargetExposure">The exposure to apply to the target.</param>
/// <param name="Signature">Signature of the target.</param>
/// <param name="MsilHash">Hash of the target when the modifier was made.</param>
/// <param name="Flagged">True when a game update changed the target and the modifier needs review.</param>
/// <param name="FlagReason">Why the modifier is flagged.</param>
public sealed record ModifierDefinition(
    string Name,
    string AssemblyName,
    string TypeName,
    ModifierType Type,
    ImmutableArray<Exposure> TargetExposure,
    ModifierSignature Signature,
    string MsilHash,
    bool Flagged,
    string? FlagReason)
{
    /// <inheritdoc />
    public bool Equals(ModifierDefinition? other) =>
        other is not null
        && Name == other.Name
        && AssemblyName == other.AssemblyName
        && TypeName == other.TypeName
        && Type == other.Type
        && SequenceEquality.Equal(TargetExposure, other.TargetExposure)
        && Signature == other.Signature
        && MsilHash == other.MsilHash
        && Flagged == other.Flagged
        && FlagReason == other.FlagReason;

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Name);
        hash.Add(AssemblyName);
        hash.Add(TypeName);
        hash.Add(Type);
        SequenceEquality.AddTo(ref hash, TargetExposure);
        hash.Add(Signature);
        hash.Add(MsilHash);
        hash.Add(Flagged);
        hash.Add(FlagReason);

        return hash.ToHashCode();
    }
}
