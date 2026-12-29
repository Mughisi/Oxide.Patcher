using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// The layer files of a project in the order they apply, each with its path. A value: the operations return a new list. Equality compares the layers by value and the paths
/// as text. <see cref="ProjectSession.ApplyLayers"/> takes an edit of it, so that a layer and its file always move together.
/// </summary>
/// <param name="Layers">The layers, lowest first.</param>
/// <param name="Paths">
/// The file of each layer, parallel to <paramref name="Layers"/>: relative to the project file, or a full path for one on another drive; null for a layer that has no file yet.
/// </param>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "The layers are a stack: each applies on top of the ones before it. It is not a Stack<T>.")]
public sealed record LayerStack(ImmutableArray<Layer> Layers, ImmutableArray<string?> Paths)
{
    /// <summary>
    /// The list with a layer added at the end, so that it applies last.
    /// </summary>
    /// <param name="layer">The layer.</param>
    /// <param name="path">Its file, as <see cref="LayerFileCheck.StoredPath"/> gives it; null to have a save name one after the layer.</param>
    /// <returns>The new list.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="layer"/> is null.</exception>
    public LayerStack Add(Layer layer, string? path)
    {
        ArgumentNullException.ThrowIfNull(layer);

        return new LayerStack(Layers.Add(layer), Paths.Add(path));
    }

    /// <summary>
    /// The list with the layer at <paramref name="from"/> moved to <paramref name="to"/>; the ones between move over.
    /// </summary>
    /// <param name="from">Where the layer is.</param>
    /// <param name="to">Where it goes.</param>
    /// <returns>The new list; this one when both are the same.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The list has no layer at one of the positions.</exception>
    public LayerStack Move(int from, int to)
    {
        ThrowIfNoLayer(from, nameof(from));
        ThrowIfNoLayer(to, nameof(to));

        if (from == to)
        {
            return this;
        }

        var layer = Layers[from];
        var path = Paths[from];

        return new LayerStack(Layers.RemoveAt(from).Insert(to, layer), Paths.RemoveAt(from).Insert(to, path));
    }

    /// <summary>
    /// The list without the layer at <paramref name="index"/>. Its file is not touched, now or by a later save.
    /// </summary>
    /// <param name="index">Where the layer is.</param>
    /// <returns>The new list.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The list has no layer at <paramref name="index"/>.</exception>
    /// <exception cref="InvalidOperationException">It is the only layer: a project keeps one.</exception>
    public LayerStack Remove(int index)
    {
        ThrowIfNoLayer(index, nameof(index));

        return Layers.Length == 1
            ? throw new InvalidOperationException(LastLayer)
            : new LayerStack(Layers.RemoveAt(index), Paths.RemoveAt(index));
    }

    /// <inheritdoc />
    public bool Equals(LayerStack? other) => other is not null && Layers.SequenceEqual(other.Layers) && Paths.SequenceEqual(other.Paths, StringComparer.Ordinal);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var layer in Layers)
        {
            hash.Add(layer);
        }

        foreach (var path in Paths)
        {
            hash.Add(path, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    internal const string LastLayer = "The last layer file cannot be removed.";

    private void ThrowIfNoLayer(int index, string name)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index, name);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Layers.Length, name);
    }
}
