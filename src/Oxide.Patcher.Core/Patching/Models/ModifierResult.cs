using Oxide.Patcher.Models;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// The result of applying one modifier.
/// </summary>
/// <param name="Name">The modifier's name.</param>
/// <param name="Outcome">What happened: <see cref="HookOutcome.Applied"/>, <see cref="HookOutcome.Skipped"/> (flagged) or <see cref="HookOutcome.Failed"/>.</param>
/// <param name="Reason">Why the modifier was skipped or failed; null when it was applied.</param>
/// <param name="AssemblyName">The assembly the modifier belongs to.</param>
/// <param name="Signature">
/// The modifier's full signature. A modifier name is not unique (overloads share <c>Type::member</c>), so a caller finds the modifier again by
/// assembly, name and this signature.
/// </param>
public sealed record ModifierResult(string Name, HookOutcome Outcome, string? Reason, string? AssemblyName = null, ModifierSignature? Signature = null);
