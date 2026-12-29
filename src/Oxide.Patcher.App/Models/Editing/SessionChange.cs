using Oxide.Patcher.App.Editing;

namespace Oxide.Patcher.App.Models.Editing;

/// <summary>
/// The argument of <see cref="ProjectSession.Changed"/>.
/// </summary>
/// <param name="Description">
/// The description given to the edit; for <see cref="SessionChangeKind.Undo"/> and <see cref="SessionChangeKind.Redo"/> the description
/// of the edit that was undone or redone, for <see cref="SessionChangeKind.Saved"/> the text <c>Save</c>.
/// </param>
/// <param name="Kind">What happened.</param>
public sealed record SessionChange(string Description, SessionChangeKind Kind);
