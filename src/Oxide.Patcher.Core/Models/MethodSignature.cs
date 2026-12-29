using System.Collections.Immutable;

namespace Oxide.Patcher.Models;

/// <summary>
/// Signature of a method. Equality compares <see cref="Parameters"/> element by element.
/// </summary>
/// <param name="Exposure">Method visibility.</param>
/// <param name="ReturnType">Return type as a fully qualified type name.</param>
/// <param name="Name">Method name.</param>
/// <param name="Parameters">Parameter types as fully qualified type names.</param>
public sealed record MethodSignature(MethodExposure Exposure, string ReturnType, string Name, ImmutableArray<string> Parameters)
{
    /// <inheritdoc />
    public bool Equals(MethodSignature? other)
    {
        if (other is null)
        {
            return false;
        }

        return Exposure == other.Exposure
            && ReturnType == other.ReturnType
            && Name == other.Name
            && SequenceEquality.Equal(Parameters, other.Parameters);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Exposure);
        hash.Add(ReturnType);
        hash.Add(Name);
        SequenceEquality.AddTo(ref hash, Parameters);

        return hash.ToHashCode();
    }
}
