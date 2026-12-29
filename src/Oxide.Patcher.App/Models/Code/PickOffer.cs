using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// Whether a hook can go to a line or an instruction of the code shown, and what the button there says (<see cref="MethodCodeViewModel.PickCommand"/> takes it, and
/// <see cref="ModifyHookEditorViewModel.ReplaceCommand"/> the offer to replace the instruction).
/// </summary>
/// <param name="IsAvailable">Whether it can be picked.</param>
/// <param name="Text">What picking it does: "Move this hook here", "Add a hook before A".</param>
/// <param name="Reason">Why it cannot be picked; null when it can.</param>
/// <param name="Row">The instruction of the body shown that the hook goes in front of; null when it cannot be picked.</param>
public sealed record PickOffer(bool IsAvailable, string Text, string? Reason, int? Row)
{
    /// <summary>
    /// What to say about the button: why it is off, or else what it does.
    /// </summary>
    public string Help => Reason ?? Text;

    // The body the row counts: an offer of another one than is shown is not taken.
    internal object? Body { get; init; }

    // For a place after a line: the statement of that line (where its IL starts).
    internal int? After { get; init; }

    // For "Replace this instruction": where the hook goes, and the instruction it gets there.
    internal NewHookPlace? Place { get; init; }

    internal InstructionData? Copy { get; init; }

    // Whether the reason is no news to the user (nothing is selected, the hook is there already), so that only the button says it.
    internal bool IsQuiet { get; init; }
}
