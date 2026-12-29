namespace Oxide.Patcher.Serialization.Projects;

/// <summary>
/// Loads and saves one <see cref="Oxide.Patcher.Models.Layer"/> to wherever it is kept.
/// </summary>
public interface ILayerStore
{
    /// <summary>
    /// Loads the layer. Expected problems (the layer does not exist, is damaged or partly unusable) are returned as
    /// diagnostics in the result and are not thrown; the layer is null when nothing usable could be read.
    /// </summary>
    /// <param name="ct">Cancels the load; the only exception this method throws is the resulting <see cref="OperationCanceledException"/>.</param>
    /// <returns>The layer and everything worth telling the user about it.</returns>
    ValueTask<LayerLoadResult> LoadAsync(CancellationToken ct);

    /// <summary>
    /// Saves the layer so that a later <see cref="LoadAsync"/> returns an equal layer up to canonical ordering (a store may sort manifests, hooks, modifiers and fields). A failed save (for example a full
    /// disk) throws and leaves the previously saved layer intact.
    /// </summary>
    /// <param name="layer">The layer to save.</param>
    /// <param name="ct">Cancels the save; a cancelled save changes nothing.</param>
    /// <returns>A task that completes when the layer is saved.</returns>
    ValueTask SaveAsync(Oxide.Patcher.Models.Layer layer, CancellationToken ct);
}
