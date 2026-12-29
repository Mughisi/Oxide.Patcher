using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Text;

/// <summary>
/// Makes the rows of the Problems tab, and the text of the ILVerify tab, from the report of a run.
/// </summary>
public static class PatchProblems
{
    private const string _fix = "Fix in editor";
    private const string _open = "Open hook";
    private const string _notVerified = "This hook could not be verified.";
    private const string _otherMethods = "Every other changed method: 0 errors";
    private const string _didNotRun = "ILVerify did not run, so no method was checked. The Patch log says why.";
    private const string _modifiersNotChecked = "Methods that only a modifier changed were not checked.";
    private const string _putBack = "A method with an error is put back to its original code, so nothing broken is written.";

    /// <summary>
    /// The problems of a run: the hooks at fault, then those that were not applied because of another hook, then the skipped ones, then the warnings and errors
    /// that none of those rows says already; each group in the order of the report. Information stays in the log.
    /// </summary>
    /// <param name="report">The report of the run.</param>
    /// <param name="nameOf">The name of a hook the report does not list, for a diagnostic about it; null when it has none.</param>
    /// <returns>The rows.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static ImmutableArray<PatchProblem> Of(PatchReport report, Func<HookId, string?> nameOf)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(nameOf);

        var listed = report.Hooks.Where(static hook => hook.Outcome != HookOutcome.Applied).ToList();
        var rows = listed.Select(Row).ToList();
        rows.AddRange(
            report.Diagnostics
                .Where(diagnostic => diagnostic.Severity != Severity.Info && !IsSaid(diagnostic, listed))
                .Select(diagnostic => new PatchProblem(
                    PatchProblemKind.Other,
                    diagnostic.Hook,
                    TitleOf(diagnostic, report, nameOf),
                    PatchLogBuilder.OneLine(diagnostic.Message),
                    diagnostic.Hook is null ? null : _open)
                {
                    IsError = diagnostic.Severity == Severity.Error,
                }));

        // A stable sort: each kind keeps the order of the report.
        return [.. rows.OrderBy(static row => row.Kind)];
    }

    /// <summary>
    /// The text of the ILVerify tab for a run that was to verify, saying no more than the run knows. That ILVerify did not run, when the report has no
    /// <see cref="PatchReport.Verification"/>. Otherwise: the errors of each rejected method (from the hook at fault, or once for the method when that is
    /// not known) and those a method kept after it got its code back; that the other methods it checked have none; the methods it could not check;
    /// that methods only a modifier changed are not checked; and, when everything changed was checked and no error is left, that nothing broken is written.
    /// </summary>
    internal static string VerifierText(PatchReport report)
    {
        if (report.Verification is not { } verification)
        {
            return _didNotRun;
        }

        var rejected = report.Diagnostics
            .Where(static diagnostic => diagnostic.Code == DiagnosticCodes.VerifierRejectedMethod)
            .Select(diagnostic => report.Hooks.FirstOrDefault(hook => IsAbout(diagnostic, hook)))
            .OfType<HookResult>()
            .Where(static hook => hook.CausedBy is null || hook.CausedBy == hook.Id)
            .Select(static hook => (hook.CausedBy is null ? string.Empty : hook.Name + ": ") + PatchLogBuilder.OneLine(hook.Reason));
        var lines = rejected.Concat(Messages(report, DiagnosticCodes.VerifierErrorsRemainAfterRollback)).Distinct().ToList();

        var modified = report.Modifiers.Any(static modifier => modifier.Outcome == HookOutcome.Applied);
        var everythingChecked = verification.NotFullyChecked == 0 && !modified;
        if (CheckedLine(verification, everythingChecked, lines.Count > 0) is { } line)
        {
            lines.Add(line);
        }

        lines.AddRange(Messages(report, DiagnosticCodes.MethodNotVerified));
        if (modified)
        {
            lines.Add(_modifiersNotChecked);
        }

        if (everythingChecked && verification.RolledBackMethodsAreClean)
        {
            lines.Add(_putBack);
        }

        return string.Join("\n\n", lines);
    }

    /// <summary>
    /// What can be said of the methods that kept their hooks; null when there is nothing to say of them.
    /// </summary>
    private static string? CheckedLine(VerificationSummary verification, bool everythingChecked, bool afterOthers)
    {
        var other = afterOthers ? "other " : string.Empty;

        return verification switch
        {
            { Checked: > 0 } when everythingChecked => _otherMethods,
            { Checked: 1 } => $"1 {other}hooked method checked: 0 errors",
            { Checked: > 1 } => string.Create(CultureInfo.InvariantCulture, $"{verification.Checked} {other}hooked methods checked: 0 errors"),
            { NotFullyChecked: > 0 } => $"No {other}hooked method was checked completely.",
            _ => afterOthers ? null : "No method had a hook to check.",
        };
    }

    private static IEnumerable<string> Messages(PatchReport report, string code) =>
        report.Diagnostics.Where(diagnostic => diagnostic.Code == code).Select(static diagnostic => PatchLogBuilder.OneLine(diagnostic.Message));

    private static PatchProblem Row(HookResult hook)
    {
        var text = string.IsNullOrWhiteSpace(hook.Reason) ? hook.Outcome.ToString() : PatchLogBuilder.OneLine(hook.Reason);
        if (hook.Outcome == HookOutcome.Skipped)
        {
            return new PatchProblem(PatchProblemKind.Skipped, hook.Id, hook.Name, text, _open);
        }

        if (hook.CausedBy is not { } cause || cause == hook.Id)
        {
            return new PatchProblem(PatchProblemKind.AtFault, hook.Id, hook.Name, text, _fix);
        }

        var sentence = text.EndsWith('.') ? text : text + ".";

        return new PatchProblem(PatchProblemKind.BecauseOfAnother, hook.Id, hook.Name, $"{sentence} {_notVerified}", _open);
    }

    // A hook id is only unique within one assembly, so the assembly decides when both name it.
    private static bool IsAbout(Diagnostic diagnostic, HookResult hook) =>
        diagnostic.Hook == hook.Id
        && (diagnostic.Assembly is null || hook.AssemblyName is null || string.Equals(diagnostic.Assembly, hook.AssemblyName, StringComparison.OrdinalIgnoreCase));

    // The engine reports a failed hook's reason as it is or after the hook's name. A diagnostic about no hook repeats a reason only when it is the reason.
    private static bool IsSaid(Diagnostic diagnostic, List<HookResult> listed) =>
        listed.Any(hook => hook.Reason is { Length: > 0 } reason
            && (diagnostic.Hook is null
                ? string.Equals(diagnostic.Message, reason, StringComparison.Ordinal)
                : IsAbout(diagnostic, hook) && diagnostic.Message.Contains(reason, StringComparison.Ordinal)));

    private static string TitleOf(Diagnostic diagnostic, PatchReport report, Func<HookId, string?> nameOf) =>
        diagnostic.Hook is { } id
            ? report.Hooks.FirstOrDefault(hook => IsAbout(diagnostic, hook))?.Name ?? nameOf(id) ?? diagnostic.Code
            : diagnostic.Code;
}
