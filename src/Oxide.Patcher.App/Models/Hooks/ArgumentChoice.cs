using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Hooks;

/// <summary>
/// One choice of what a Simple hook passes.
/// </summary>
/// <param name="Value">What the hook gets.</param>
/// <param name="Label">The words for it.</param>
public sealed record ArgumentChoice(ArgumentBehavior Value, string Label);
