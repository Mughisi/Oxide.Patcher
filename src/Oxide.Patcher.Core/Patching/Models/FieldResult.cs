namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// The result of adding one new field.
/// </summary>
/// <param name="Name">The field, written <c>Type::Name</c>.</param>
/// <param name="Outcome">What happened: <see cref="HookOutcome.Applied"/>, <see cref="HookOutcome.Skipped"/> (flagged, or already added) or <see cref="HookOutcome.Failed"/>.</param>
/// <param name="Reason">Why the field was skipped or failed; null when it was added.</param>
/// <param name="AssemblyName">The assembly the field is added to; <c>Type::Name</c> is only unique within one assembly.</param>
public sealed record FieldResult(string Name, HookOutcome Outcome, string? Reason, string? AssemblyName = null);
