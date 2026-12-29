using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Patching;

/// <summary>
/// One diagnostic of the last patch run.
/// </summary>
/// <param name="Code">The stable code, for example <c>OXP2201</c>.</param>
/// <param name="Severity">How serious it is.</param>
/// <param name="Message">What the engine said.</param>
/// <param name="HookName">The name of the hook it is about, when it is about one the report lists; otherwise null.</param>
/// <param name="Hook">The hook it is about, when there is one.</param>
public sealed record DiagnosticRow(string Code, Severity Severity, string Message, string? HookName, HookId? Hook);
