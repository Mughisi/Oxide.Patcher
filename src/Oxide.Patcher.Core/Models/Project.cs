using System.Collections.Immutable;

namespace Oxide.Patcher.Models;

/// <summary>
/// A patcher project: where the game assemblies are and which layers to apply. Equality compares the layers element by element.
/// </summary>
/// <param name="Name">The project name.</param>
/// <param name="TargetDirectory">
/// Directory of the game assemblies. A project file loaded by <c>ProjectFile</c> has a relative path resolved against the
/// project file's directory; any other value is kept as written (a Windows path stays verbatim on every OS).
/// </param>
/// <param name="OxideCorePath">Path of Oxide.Core relative to the input source; null means <c>Oxide.Core.dll</c>.</param>
/// <param name="Layers">The layers, lowest first.</param>
public sealed record Project(string Name, string TargetDirectory, string? OxideCorePath, ImmutableArray<Layer> Layers)
{
    /// <summary>
    /// Whether a patch checks every hooked method with ILVerify and rolls back the ones that break. On by default. A verify run (nothing is written) always checks, whatever this says.
    /// </summary>
    public bool VerifyWhenPatching { get; init; } = true;

    /// <inheritdoc />
    public bool Equals(Project? other) =>
        other is not null
        && Name == other.Name
        && TargetDirectory == other.TargetDirectory
        && OxideCorePath == other.OxideCorePath
        && VerifyWhenPatching == other.VerifyWhenPatching
        && SequenceEquality.Equal(Layers, other.Layers);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Name);
        hash.Add(TargetDirectory);
        hash.Add(OxideCorePath);
        hash.Add(VerifyWhenPatching);
        SequenceEquality.AddTo(ref hash, Layers);

        return hash.ToHashCode();
    }
}
