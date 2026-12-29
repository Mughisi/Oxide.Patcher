using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Patching;

/// <summary>
/// One row of the Problems tab.
/// </summary>
/// <param name="Kind">What it is about.</param>
/// <param name="Hook">The hook it is about; null when it is about none.</param>
/// <param name="Title">The hook's name, or the code of the diagnostic when there is no hook to name.</param>
/// <param name="Text">What happened, in one line.</param>
/// <param name="ActionText">The words of the button that opens the hook; null when there is no hook.</param>
public sealed record PatchProblem(PatchProblemKind Kind, HookId? Hook, string Title, string Text, string? ActionText)
{
    /// <summary>
    /// True for a row of kind <see cref="PatchProblemKind.Other"/> that is an error and not a warning.
    /// </summary>
    public bool IsError { get; init; }
}
