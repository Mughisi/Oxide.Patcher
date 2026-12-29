using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// The code to show for a hook that is reviewed after a game update: what its method was and what it is now. Nothing is ever written.
/// </summary>
public interface IReviewCodeService
{
    /// <summary>
    /// Decompiles a method of the old and of the new build and compares the two.
    /// </summary>
    /// <param name="gameFolder">The folder of the game's managed assemblies, which has the new build and what both builds reference.</param>
    /// <param name="oldOriginalPath">The file that holds the old build of the method's assembly, under whatever name; null when there is none.</param>
    /// <param name="key">The method.</param>
    /// <param name="proposedIndex">
    /// The instruction of the new method a hook is proposed for, counted in the untouched game method (<see cref="IndexBase.Original"/>); null when
    /// nothing is proposed. A caller that has an index of <see cref="IndexBase.Modified"/> translates it first or passes null.
    /// </param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The code; a file or a method that is missing or unreadable is said in <see cref="ReviewCode.Note"/>, not thrown.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="gameFolder"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    ValueTask<ReviewCode> LoadAsync(string gameFolder, string? oldOriginalPath, MethodKey key, int? proposedIndex, CancellationToken ct);
}
