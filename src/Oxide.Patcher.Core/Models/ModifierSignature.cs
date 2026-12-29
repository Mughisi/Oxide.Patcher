using System.Collections.Immutable;

namespace Oxide.Patcher.Models;

/// <summary>
/// Signature of a method, field or property that a modifier targets. Equality compares sequences element by element.
/// </summary>
/// <param name="Exposure">The exposure flags.</param>
/// <param name="Name">The member name.</param>
/// <param name="FullTypeName">Method return type, or field or property type, as a fully qualified type name.</param>
/// <param name="Parameters">Parameter types of a method as fully qualified type names.</param>
public sealed record ModifierSignature(
    ImmutableArray<Exposure> Exposure,
    string Name,
    string FullTypeName,
    ImmutableArray<string> Parameters)
{
    /// <inheritdoc />
    public bool Equals(ModifierSignature? other)
    {
        if (other is null)
        {
            return false;
        }

        return Name == other.Name
            && FullTypeName == other.FullTypeName
            && SequenceEquality.Equal(Exposure, other.Exposure)
            && SequenceEquality.Equal(Parameters, other.Parameters);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Name);
        hash.Add(FullTypeName);
        SequenceEquality.AddTo(ref hash, Exposure);
        SequenceEquality.AddTo(ref hash, Parameters);

        return hash.ToHashCode();
    }
}
