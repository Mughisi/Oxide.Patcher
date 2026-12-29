using System.Collections.Immutable;

namespace Oxide.Patcher.Models;

/// <summary>
/// A named set of manifests; higher layers override lower ones when merged. Equality compares the manifests element by element.
/// </summary>
/// <param name="Name">The layer name.</param>
/// <param name="Role">Read from older files and ignored: only a layer's position in <see cref="Project.Layers"/> orders it. It is not written.</param>
/// <param name="ReadOnly">True when the layer must not be edited or saved.</param>
/// <param name="TargetBuild">The game build the layer was made against, when known.</param>
/// <param name="Manifests">One manifest per assembly.</param>
public sealed record Layer(string Name, LayerRole Role, bool ReadOnly, string? TargetBuild, ImmutableArray<Manifest> Manifests)
{
    /// <inheritdoc />
    public bool Equals(Layer? other) =>
        other is not null
        && Name == other.Name
        && Role == other.Role
        && ReadOnly == other.ReadOnly
        && TargetBuild == other.TargetBuild
        && SequenceEquality.Equal(Manifests, other.Manifests);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Name);
        hash.Add(Role);
        hash.Add(ReadOnly);
        hash.Add(TargetBuild);
        SequenceEquality.AddTo(ref hash, Manifests);

        return hash.ToHashCode();
    }
}
