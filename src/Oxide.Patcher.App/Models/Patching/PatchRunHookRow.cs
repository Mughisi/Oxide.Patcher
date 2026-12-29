using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Models.Patching;

/// <summary>
/// One hook the last patch run did not apply: what it is called, where it points, why it was not applied, and what happened to it.
/// </summary>
/// <param name="HookId">The hook's identity (with <paramref name="AssemblyName"/> it finds the hook again).</param>
/// <param name="HookName">The unique hook name.</param>
/// <param name="TypeMethod">The method the hook targets as <c>Type::Method(ParameterTypes)</c>; empty when the hook is not in the project that was run.</param>
/// <param name="Reason">Why the hook was not applied: the reason of the report, or the name of the outcome when the report gave none.</param>
/// <param name="Outcome">Skipped or Failed.</param>
/// <param name="AssemblyName">The assembly the hook targets, when the report says.</param>
public sealed record PatchRunHookRow(HookId HookId, string HookName, string TypeMethod, string Reason, HookOutcome Outcome, string? AssemblyName);
