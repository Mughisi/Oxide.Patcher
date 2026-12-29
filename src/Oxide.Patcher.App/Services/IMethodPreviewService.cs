using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Shows one method as the hooks before a given one leave it. Nothing is written anywhere.
/// </summary>
public interface IMethodPreviewService
{
    /// <summary>
    /// Applies the hooks before <paramref name="before"/> to a method, as a patch run does, and decompiles the result.
    /// </summary>
    /// <param name="session">The open project; it is read before the method returns, so call it on the thread that owns the session.</param>
    /// <param name="gameFolder">The folder of the game's managed assemblies; a full path. It is only read.</param>
    /// <param name="method">The method.</param>
    /// <param name="before">The hook to stop in front of, taken as if it were enabled and not flagged; null applies every hook of the method.</param>
    /// <param name="ct">Cancels the preview.</param>
    /// <returns>What there is to show, or why there is nothing; a missing folder or method is a result, not an exception.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    ValueTask<PreviewedMethod> PreviewAsync(ProjectSession session, string gameFolder, MethodKey method, HookId? before, CancellationToken ct);

    /// <summary>
    /// Applies the hooks before <paramref name="hook"/> and that hook, as a patch run does, and decompiles the result: what the method reads as with the hook in it.
    /// The last of <see cref="MethodPreview.Earlier"/> says whether the hook applied; there is no <see cref="MethodPreview.Own"/>.
    /// </summary>
    /// <param name="session">The open project; it is read before the method returns, so call it on the thread that owns the session.</param>
    /// <param name="gameFolder">The folder of the game's managed assemblies; a full path. It is only read.</param>
    /// <param name="method">The method.</param>
    /// <param name="hook">The hook, taken as if it were enabled and not flagged.</param>
    /// <param name="ct">Cancels the preview.</param>
    /// <returns>What there is to show, or why there is nothing.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    ValueTask<PreviewedMethod> PreviewThroughAsync(ProjectSession session, string gameFolder, MethodKey method, HookId hook, CancellationToken ct);

    /// <summary>
    /// Applies the hooks before <paramref name="before"/> and then that hook, without writing or decompiling anything: for what <paramref name="before"/> inserts
    /// (<see cref="MethodPreview.Own"/>), which is out of date in an earlier preview once the hook itself is edited. Takes milliseconds.
    /// </summary>
    /// <param name="session">The open project; it is read before the method returns, so call it on the thread that owns the session.</param>
    /// <param name="gameFolder">The folder of the game's managed assemblies; a full path. It is only read.</param>
    /// <param name="method">The method.</param>
    /// <param name="before">The hook, taken as if it were enabled and not flagged.</param>
    /// <param name="ct">Cancels the work.</param>
    /// <returns>The instructions and outcomes, never any code; or why there are none.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    ValueTask<PreviewedMethod> WeaveAsync(ProjectSession session, string gameFolder, MethodKey method, HookId before, CancellationToken ct);
}
