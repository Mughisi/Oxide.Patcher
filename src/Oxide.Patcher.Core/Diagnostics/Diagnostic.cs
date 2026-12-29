using Oxide.Patcher.Models;

namespace Oxide.Patcher.Diagnostics;

/// <summary>
/// One finding reported by the model, file, assembly, patching or verification code.
/// Expected failures are reported as diagnostics instead of being thrown.
/// </summary>
/// <param name="Code">Stable code such as <c>OXP2201</c>; see <see cref="DiagnosticCodes"/>.</param>
/// <param name="Severity">How serious the finding is.</param>
/// <param name="Message">Human readable message.</param>
/// <param name="Hook">The hook the finding is about, when there is one.</param>
/// <param name="Assembly">The assembly file the finding is about, when there is one.</param>
/// <param name="Line">1-based line in the source file, when there is one.</param>
/// <param name="Column">1-based column in the source file, when there is one.</param>
/// <param name="Source">
/// Where the finding comes from, when known: the path of the file a reader was reading (which <paramref name="Line"/> and
/// <paramref name="Column"/> point into) or the name of the layer the layer merge was looking at.
/// </param>
public sealed record Diagnostic(
    string Code,
    Severity Severity,
    string Message,
    HookId? Hook = null,
    string? Assembly = null,
    int? Line = null,
    int? Column = null,
    string? Source = null)
{
    /// <summary>
    /// This diagnostic with <see cref="Source"/> set to <paramref name="source"/>, unless it already names one.
    /// </summary>
    internal Diagnostic WithSource(string source) => Source is null ? this with { Source = source } : this;
}
