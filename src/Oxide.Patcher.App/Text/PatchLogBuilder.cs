using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Text;

/// <summary>
/// Builds the patch log: plain text, one line per fact, lines separated by <c>\n</c> (no trailing newline), in a fixed order. A pure function of its arguments (the start time
/// and the elapsed time come in), so the same result gives the same text. Every name, reason, message and file name is written on one line: control characters
/// (and the Unicode line and paragraph separators) become a single space, so a text cannot start a line of its own.
/// <code>
/// Oxide Patcher patch log | Verify (nothing is written)
/// Project: &lt;name&gt;
/// Started: 2026-12-21T10:30:05+01:00
/// Mode: Patch                                                                            (not in the log of a verify run)
/// ILVerify: on | did not run | requested | off   (while a run goes "on" says how it was started; "requested" is a run that ended without a report)
/// [applied] &lt;hook&gt; (&lt;assembly&gt;) | [skipped] &lt;hook&gt;: &lt;reason&gt; | [failed] &lt;hook&gt;: &lt;reason&gt;     (one per hook, report order)
/// Modifiers: A applied, S skipped, F failed
/// Fields: A applied, S skipped, F failed
/// [info|warning|error] &lt;code&gt; &lt;message&gt;                                                       (one per diagnostic)
/// Failed: &lt;message&gt;                                                                      (only when the run failed with a write error)
/// &lt;verify result&gt; | &lt;result summary&gt; then Written: &lt;file&gt; per written file
/// The previous patch had already written N files to &lt;folder&gt;                              (only when the run took over from a patch that was writing)
/// A of T hooks applied, S skipped, F failed, W warnings    (1 hook, 1 warning in the singular)
/// Elapsed: 3.2 s
/// </code>
/// While a run goes the log is its header and a line per outcome as the engine reports it (<see cref="Running"/>); the finished log above replaces it.
/// </summary>
internal static class PatchLogBuilder
{
    private const string _verifyTitle = "Verify (nothing is written)";
    private const string _verifyOn = "ILVerify: on";
    private const string _verifyOff = "ILVerify: off";
    private const string _verifyDone = "Verify done, nothing written";

    /// <summary>
    /// The log of a run that ended with a result: the header, every hook, the modifier and field counts, the diagnostics, what was written, the totals and the time.
    /// </summary>
    /// <param name="result">The result of the run; its mode says whether the run was a verify run (<see cref="PatchWriteMode.DryRun"/>).</param>
    /// <param name="projectName">The name of the project that was run.</param>
    /// <param name="startedAt">When the run started.</param>
    /// <param name="verifyWasOn">Whether the run verified the hooked methods with ILVerify.</param>
    /// <param name="resultSummary">The line the view-model shows for what the run did to the disk; written as the result line when it is not empty (else one is worked out from the result).</param>
    /// <param name="failure">Why the run failed, when it did and the report is kept anyway (a failed write); written as a <c>Failed:</c> line.</param>
    /// <param name="earlierWrite">What a patch this run took over from had written; a line of its own after what this run did, when it is not empty.</param>
    /// <param name="kinds">Receives one entry for every line of the text, in order; null when nobody asks.</param>
    /// <returns>The log text.</returns>
    public static string Build(PatchRunResult result, string projectName, DateTimeOffset startedAt, bool verifyWasOn, string? resultSummary = null, string? failure = null, string? earlierWrite = null, ICollection<PatchLogKind>? kinds = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        var report = result.Report;
        var log = new Writer(kinds);
        Header(log, result.WriteMode, projectName, startedAt, !verifyWasOn ? _verifyOff : result.Report.Verification is null ? "ILVerify: did not run" : _verifyOn);
        HookLines(log, report.Hooks);

        CountsLine(log, "Modifiers", report.Modifiers.Select(static modifier => modifier.Outcome));
        CountsLine(log, "Fields", report.Fields.Select(static field => field.Outcome));
        foreach (var diagnostic in report.Diagnostics)
        {
            log.Line(KindOf(diagnostic.Severity), $"[{SeverityName(diagnostic.Severity)}] {OneLine(diagnostic.Code)} {OneLine(diagnostic.Message)}");
        }

        if (!string.IsNullOrWhiteSpace(failure))
        {
            log.Line(PatchLogKind.Failed, $"Failed: {OneLine(failure)}");
        }

        if (result.WriteMode == PatchWriteMode.DryRun)
        {
            log.Line(PatchLogKind.Total, VerifyResult(report));
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(resultSummary))
            {
                log.Line(PatchLogKind.Total, OneLine(resultSummary));
            }
            else if (result.WrittenFiles.IsDefaultOrEmpty)
            {
                log.Line(PatchLogKind.Total, "Nothing was written");
            }

            WrittenLines(log, result.WrittenFiles);
        }

        if (!string.IsNullOrWhiteSpace(earlierWrite))
        {
            log.Line(PatchLogKind.Warning, OneLine(earlierWrite));
        }

        var applied = report.Hooks.Count(static hook => hook.Outcome == HookOutcome.Applied);
        var skipped = report.Hooks.Count(static hook => hook.Outcome == HookOutcome.Skipped);
        var failed = report.Hooks.Count(static hook => hook.Outcome == HookOutcome.Failed);
        var hooks = report.Hooks.Length == 1 ? "hook" : "hooks";
        var warnings = report.Warnings == 1 ? "warning" : "warnings";
        log.Line(PatchLogKind.Total, string.Create(CultureInfo.InvariantCulture, $"{applied} of {report.Hooks.Length} {hooks} applied, {skipped} skipped, {failed} failed, {report.Warnings} {warnings}"));
        log.Line(PatchLogKind.Information, string.Create(CultureInfo.InvariantCulture, $"Elapsed: {result.Elapsed.TotalSeconds:0.0} s"));

        return log.ToString();
    }

    /// <summary>
    /// The log of a run that ended without a report (the runner threw, or the run was cancelled): the header, the hook lines the run had while it went, the headline, what the run did to the disk, if anything.
    /// </summary>
    /// <param name="mode">How the run was started.</param>
    /// <param name="projectName">The name of the project that was run.</param>
    /// <param name="startedAt">When the run started.</param>
    /// <param name="verifyWasOn">Whether the run was to verify the hooked methods with ILVerify.</param>
    /// <param name="headline">What happened: <c>Failed: &lt;message&gt;</c>, <c>Cancelled</c> or <c>Cancelled after writing N files</c>.</param>
    /// <param name="resultSummary">What the run did to the disk; written after the headline when it is not empty and not the headline itself.</param>
    /// <param name="written">The files the run wrote, in write order.</param>
    /// <param name="earlierWrite">What a patch this run took over from had written; the last line, when it is not empty.</param>
    /// <param name="headlineKind">What the headline is: a failure, or (by default) a warning, as for a cancelled run.</param>
    /// <param name="kinds">Receives one entry for every line of the text, in order; null when nobody asks.</param>
    /// <param name="hooks">The outcomes the run had reported when it ended, in the order they were reported; a line each, after the header.</param>
    /// <returns>The log text.</returns>
    public static string BuildStopped(
        PatchWriteMode mode,
        string projectName,
        DateTimeOffset startedAt,
        bool verifyWasOn,
        string headline,
        string resultSummary,
        ImmutableArray<string> written,
        string? earlierWrite = null,
        PatchLogKind headlineKind = PatchLogKind.Warning,
        ICollection<PatchLogKind>? kinds = null,
        IEnumerable<HookResult>? hooks = null)
    {
        var log = new Writer(kinds);
        // Nothing says whether ILVerify ran in a run that ended without a report.
        Header(log, mode, projectName, startedAt, verifyWasOn ? "ILVerify: requested" : _verifyOff);
        HookLines(log, hooks ?? []);
        var line = OneLine(headline);
        var summary = OneLine(resultSummary);
        log.Line(headlineKind, line);
        if (summary.Length > 0 && !string.Equals(summary, line, StringComparison.Ordinal))
        {
            log.Line(PatchLogKind.Total, summary);
        }

        WrittenLines(log, written);
        if (!string.IsNullOrWhiteSpace(earlierWrite))
        {
            log.Line(PatchLogKind.Warning, OneLine(earlierWrite));
        }

        return log.ToString();
    }

    /// <summary>
    /// What a verify run came to, in one line: <c>Verify done, nothing written</c>, followed by how many hooks, modifiers and fields were not applied when any were
    /// (<c>: 2 failed, 7 skipped</c>; a part that is 0 is left out).
    /// </summary>
    /// <param name="report">The report of the run.</param>
    /// <returns>The line.</returns>
    public static string VerifyResult(PatchReport report)
    {
        var parts = NotApplied(report);

        return parts.Count == 0 ? _verifyDone : $"{_verifyDone}: {string.Join(", ", parts)}";
    }

    /// <summary>
    /// How many hooks, modifiers and fields failed and were skipped (<c>2 failed</c>, <c>7 skipped</c>); a part that is 0 is left out.
    /// </summary>
    internal static List<string> NotApplied(PatchReport report)
    {
        var outcomes = report.Hooks.Select(static hook => hook.Outcome)
            .Concat(report.Modifiers.Select(static modifier => modifier.Outcome))
            .Concat(report.Fields.Select(static field => field.Outcome))
            .ToList();
        var failed = outcomes.Count(static outcome => outcome == HookOutcome.Failed);
        var skipped = outcomes.Count(static outcome => outcome == HookOutcome.Skipped);
        var parts = new List<string>(2);
        if (failed > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{failed} failed"));
        }

        if (skipped > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{skipped} skipped"));
        }

        return parts;
    }

    private static void HookLines(Writer log, IEnumerable<HookResult> hooks)
    {
        foreach (var hook in hooks)
        {
            HookLine(log, hook);
        }
    }

    private static void HookLine(Writer log, HookResult hook)
    {
        switch (hook.Outcome)
        {
            case HookOutcome.Applied:
                log.Line(PatchLogKind.Applied, hook.AssemblyName is { } assembly ? $"[applied] {OneLine(hook.Name)} ({OneLine(assembly)})" : $"[applied] {OneLine(hook.Name)}");
                break;
            case HookOutcome.Skipped:
                log.Line(PatchLogKind.Skipped, $"[skipped] {OneLine(hook.Name)}: {Reason(hook.Reason)}");
                break;
            default:
                log.Line(PatchLogKind.Failed, $"[failed] {OneLine(hook.Name)}: {Reason(hook.Reason)}");
                break;
        }
    }

    private static void Header(Writer log, PatchWriteMode mode, string projectName, DateTimeOffset startedAt, string verification)
    {
        var verifyRun = mode == PatchWriteMode.DryRun;
        log.Line(PatchLogKind.Information, verifyRun ? _verifyTitle : "Oxide Patcher patch log");
        log.Line(PatchLogKind.Information, $"Project: {OneLine(projectName)}");
        log.Line(PatchLogKind.Information, "Started: " + startedAt.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture));
        if (!verifyRun)
        {
            log.Line(PatchLogKind.Information, "Mode: Patch");
        }

        log.Line(PatchLogKind.Information, verification);
    }

    private static void WrittenLines(Writer log, ImmutableArray<string> written)
    {
        if (written.IsDefault)
        {
            return;
        }

        foreach (var file in written)
        {
            log.Line(PatchLogKind.Information, $"Written: {OneLine(file)}");
        }
    }

    private static string Reason(string? reason) => string.IsNullOrWhiteSpace(reason) ? "no reason given" : OneLine(reason);

    private static PatchLogKind KindOf(Severity severity) => severity switch
    {
        Severity.Info => PatchLogKind.Information,
        Severity.Warning => PatchLogKind.Warning,
        _ => PatchLogKind.Failed,
    };

    private static void CountsLine(Writer log, string what, IEnumerable<HookOutcome> outcomes)
    {
        int applied = 0, skipped = 0, failed = 0;
        foreach (var outcome in outcomes)
        {
            switch (outcome)
            {
                case HookOutcome.Applied:
                    applied++;
                    break;
                case HookOutcome.Skipped:
                    skipped++;
                    break;
                default:
                    failed++;
                    break;
            }
        }

        var kind = failed > 0 ? PatchLogKind.Failed : skipped > 0 ? PatchLogKind.Skipped : applied > 0 ? PatchLogKind.Applied : PatchLogKind.Information;
        log.Line(kind, string.Create(CultureInfo.InvariantCulture, $"{what}: {applied} applied, {skipped} skipped, {failed} failed"));
    }

    private static string SeverityName(Severity severity) => severity switch
    {
        Severity.Info => "info",
        Severity.Warning => "warning",
        _ => "error",
    };

    /// <summary>
    /// The text on one line: every run of control characters and line or paragraph separators becomes a single space, and the ends are trimmed.
    /// </summary>
    internal static string OneLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var c in text)
        {
            if (char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                pendingSpace = true;
                continue;
            }

            if (pendingSpace && result.Length > 0)
            {
                result.Append(' ');
            }

            pendingSpace = false;
            result.Append(c);
        }

        return result.ToString().Trim();
    }

    /// <summary>
    /// The log of a run that is going: the header, then a line for each outcome as it is reported, worded and coloured as in the finished log. A hook that is
    /// reported again (verification rolled it back) gets another line.
    /// </summary>
    internal sealed class Running
    {
        private readonly PatchWriteMode _mode;
        private readonly string _projectName;
        private readonly DateTimeOffset _startedAt;
        private readonly bool _verify;
        private readonly List<HookResult> _hooks = [];
        private readonly List<PatchLogKind> _kinds = [];
        private Writer _log;

        /// <summary>
        /// A log with the header alone; the arguments are those of <see cref="Build"/>.
        /// </summary>
        public Running(PatchWriteMode mode, string projectName, DateTimeOffset startedAt, bool verifyWasOn)
        {
            _mode = mode;
            _projectName = projectName;
            _startedAt = startedAt;
            _verify = verifyWasOn;
            _log = Start();
        }

        /// <summary>
        /// The outcomes reported so far, in the order they were reported.
        /// </summary>
        public IReadOnlyList<HookResult> Hooks => _hooks;

        /// <summary>
        /// The log so far.
        /// </summary>
        public string Text => _log.ToString();

        /// <summary>
        /// What each line of <see cref="Text"/> says; a copy.
        /// </summary>
        public IReadOnlyList<PatchLogKind> Kinds => [.. _kinds];

        /// <summary>
        /// Adds the line of an outcome.
        /// </summary>
        public void Add(HookResult hook)
        {
            _hooks.Add(hook);
            HookLine(_log, hook);
        }

        /// <summary>
        /// Takes the hook lines out again: the engine starts over.
        /// </summary>
        public void Restart()
        {
            _hooks.Clear();
            _kinds.Clear();
            _log = Start();
        }

        private Writer Start()
        {
            var log = new Writer(_kinds);
            // The same line as a finished log that was checked, so that the end of the run only adds lines and a selection in the log stays.
            Header(log, _mode, _projectName, _startedAt, _verify ? _verifyOn : _verifyOff);

            return log;
        }
    }

    /// <summary>
    /// The lines of a log as they are written: the text, with no line break after the last line, and the kind of each line for whoever asks.
    /// </summary>
    private sealed class Writer(ICollection<PatchLogKind>? kinds)
    {
        private readonly StringBuilder _text = new();
        private bool _started;

        public void Line(PatchLogKind kind, string text)
        {
            if (_started)
            {
                _text.Append('\n');
            }

            _started = true;
            _text.Append(text);
            kinds?.Add(kind);
        }

        public override string ToString() => _text.ToString();
    }
}
