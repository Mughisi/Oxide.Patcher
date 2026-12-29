using System.Collections.Immutable;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// A preview of a game method with its hooks applied: either all of them, or only those that run before a given hook.
/// </summary>
/// <param name="Rows">The instructions, in body order. An instruction a hook removed has no row.</param>
/// <param name="OriginalCount">How many instructions the untouched game method has.</param>
/// <param name="Earlier">The earlier hooks of the method in the order they are applied, also those that were not.</param>
/// <param name="Own">The hook the preview stops in front of; null when it shows every hook.</param>
/// <param name="ChangesBody">True when an earlier hook inserted or removed an instruction, so that a position in the rows is not the position in the game method.</param>
/// <param name="Image">The assembly with the method as the rows show it; null when it was not asked for or could not be written.</param>
public sealed record MethodPreview(ImmutableArray<PreviewRow> Rows, int OriginalCount, ImmutableArray<PreviewedHook> Earlier, PreviewedOwnHook? Own, bool ChangesBody, byte[]? Image)
{
    /// <summary>
    /// True when an earlier hook is missing from the rows because of what the folder lacks (Oxide.Core, or what the hook calls in it), so that the rows are not what
    /// a patch run with it weaves. A hook that fails for its own reasons or is flagged does not make a preview incomplete: a patch run leaves it out too.
    /// </summary>
    public bool IsIncomplete { get; init; }
}
