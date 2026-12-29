using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.Decompile;

/// <summary>
/// Decompiles single methods of a game folder; the seam the App layer and its tests use instead of <see cref="DecompilerSession"/>.
/// </summary>
public interface IMethodDecompiler
{
    /// <summary>
    /// Decompiles one method.
    /// </summary>
    /// <param name="key">The method.</param>
    /// <param name="ct">Cancels the request, also while it waits for another decompile of the same assembly.</param>
    /// <returns>The outcome; a missing method, a method without a body and a decompiler failure are results, not exceptions.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    ValueTask<DecompileResult> DecompileAsync(MethodKey key, CancellationToken ct);

    /// <summary>
    /// Tells the decompiler that the game files changed: the next request reads them again and nothing decompiled before is served any more.
    /// </summary>
    void Invalidate();
}
