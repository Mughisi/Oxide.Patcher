using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The text of the patch log: one line per fact, in a fixed order, the same text for the same result.
/// </summary>
public sealed class PatchLogBuilderTests
{
    private const string _main = "Assembly-CSharp.dll";

    private static readonly DateTimeOffset _start = new(2026, 12, 21, 10, 30, 5, TimeSpan.FromHours(1));

    private static HookId Id(int n) => new($"{n:x16}");

    private static HookResult Hook(int n, string name, HookOutcome outcome, string? reason = null, string? assembly = _main) => new(Id(n), name, outcome, reason, assembly);

    private static PatchRunResult Result(PatchReport report, PatchWriteMode mode = PatchWriteMode.DryRun, string? folder = null, double seconds = 3.2) => new(report, TimeSpan.FromSeconds(seconds), mode, folder);

    private static string[] Lines(string log) => log.Split('\n');

    private static PatchReport Mixed() =>
        new(
            [Hook(1, "OnPlayerInit", HookOutcome.Applied), Hook(2, "OnPlayerHurt", HookOutcome.Failed, "ILVerify found 1 error"), Hook(3, "OnEntitySpawned", HookOutcome.Skipped, "A clone replaces it.")],
            [new Diagnostic("OXP2201", Severity.Error, "Method rejected.", Id(2), _main), new Diagnostic("OXP0001", Severity.Warning, "Something is off.")])
        {
            Verification = new VerificationSummary(Checked: 1, NotFullyChecked: 0, RolledBackMethodsAreClean: true),
        };

    [Fact]
    public void The_log_lists_every_hook_with_its_outcome_and_reason_in_report_order()
    {
        var log = PatchLogBuilder.Build(Result(Mixed()), "Corpus", _start, verifyWasOn: true);

        Assert.Equal(
            [
                "Verify (nothing is written)",
                "Project: Corpus",
                "Started: 2026-12-21T10:30:05+01:00",
                "ILVerify: on",
                "[applied] OnPlayerInit (Assembly-CSharp.dll)",
                "[failed] OnPlayerHurt: ILVerify found 1 error",
                "[skipped] OnEntitySpawned: A clone replaces it.",
                "Modifiers: 0 applied, 0 skipped, 0 failed",
                "Fields: 0 applied, 0 skipped, 0 failed",
                "[error] OXP2201 Method rejected.",
                "[warning] OXP0001 Something is off.",
                "Verify done, nothing written: 1 failed, 1 skipped",
                "1 of 3 hooks applied, 1 skipped, 1 failed, 1 warning",
                "Elapsed: 3.2 s",
            ],
            Lines(log));
    }

    [Fact]
    public void Every_line_has_a_kind_from_what_it_says_not_from_the_text_of_a_name()
    {
        var report = Mixed() with
        {
            Modifiers = [new ModifierResult("A::x", HookOutcome.Applied, null)],
            Fields = [new FieldResult("A::f", HookOutcome.Skipped, "flagged")],
        };
        var kinds = new List<PatchLogKind>();

        var lines = Lines(PatchLogBuilder.Build(Result(report), "P", _start, verifyWasOn: true, kinds: kinds));

        Assert.Equal(lines.Length, kinds.Count);
        Assert.Equal(
            [
                PatchLogKind.Information, // title
                PatchLogKind.Information, // project
                PatchLogKind.Information, // started
                PatchLogKind.Information, // ILVerify
                PatchLogKind.Applied,
                PatchLogKind.Failed,
                PatchLogKind.Skipped,
                PatchLogKind.Applied, // modifiers
                PatchLogKind.Skipped, // fields
                PatchLogKind.Failed, // diagnostic error
                PatchLogKind.Warning, // diagnostic warning
                PatchLogKind.Total, // verify result
                PatchLogKind.Total, // counts
                PatchLogKind.Information, // elapsed
            ],
            kinds);
    }

    [Fact]
    public void A_name_that_looks_like_an_outcome_does_not_choose_the_colour_of_its_line()
    {
        var report = new PatchReport([Hook(1, "x (applied)", HookOutcome.Failed, "[applied] Failed: Written:")], [new Diagnostic("OXP0100", Severity.Info, "[error] Failed:")])
        {
            Modifiers = [new ModifierResult("A::y", HookOutcome.Failed, "no")],
            WrittenFiles = ["[failed].dll"],
        };
        var kinds = new List<PatchLogKind>();

        var lines = Lines(PatchLogBuilder.Build(Result(report, PatchWriteMode.InPlace, @"C:\Game"), "[failed] P", _start, true, "[failed] summary", "boom", "[applied] earlier", kinds));

        PatchLogKind Of(string start) => kinds[Array.FindIndex(lines, line => line.StartsWith(start, StringComparison.Ordinal))];
        Assert.Equal(PatchLogKind.Information, Of("Project:"));
        Assert.Equal(PatchLogKind.Failed, Of("[failed] x"));
        Assert.Equal(PatchLogKind.Failed, Of("Modifiers:"));
        Assert.Equal(PatchLogKind.Information, Of("Fields:"));
        Assert.Equal(PatchLogKind.Information, Of("[info]"));
        Assert.Equal(PatchLogKind.Failed, Of("Failed: boom"));
        Assert.Equal(PatchLogKind.Total, Of("[failed] summary"));
        Assert.Equal(PatchLogKind.Information, Of("Written:"));
        Assert.Equal(PatchLogKind.Warning, Of("[applied] earlier"));
    }

    [Fact]
    public void A_stopped_log_has_a_kind_for_every_line()
    {
        var failed = new List<PatchLogKind>();
        var cancelled = new List<PatchLogKind>();
        ImmutableArray<string> written = ["x.dll"];

        var first = Lines(PatchLogBuilder.BuildStopped(PatchWriteMode.InPlace, "P", _start, true, "Failed: boom", string.Empty, [], "earlier", PatchLogKind.Failed, failed));
        var second = Lines(PatchLogBuilder.BuildStopped(PatchWriteMode.DryRun, "P", _start, false, "Cancelled", "The patched assemblies were not written", written, kinds: cancelled));

        Assert.Equal(first.Length, failed.Count);
        Assert.Equal([PatchLogKind.Failed, PatchLogKind.Warning], failed[^2..]);
        Assert.Equal(second.Length, cancelled.Count);
        Assert.Equal([PatchLogKind.Warning, PatchLogKind.Total, PatchLogKind.Information], cancelled[^3..]);
    }

    [Fact]
    public void A_hook_without_a_reason_or_an_assembly_still_gets_a_complete_line()
    {
        var report = new PatchReport([Hook(1, "NoAssembly", HookOutcome.Applied, assembly: null), Hook(2, "NoReason", HookOutcome.Skipped)], []);

        var lines = Lines(PatchLogBuilder.Build(Result(report), "P", _start, verifyWasOn: false));

        Assert.Contains("ILVerify: off", lines);
        Assert.Contains("[applied] NoAssembly", lines);
        Assert.Contains("[skipped] NoReason: no reason given", lines);
    }

    [Fact]
    public void The_log_counts_modifiers_and_fields_and_lists_diagnostics_with_code_and_severity()
    {
        var report = new PatchReport(
            [],
            [
                new Diagnostic("OXP0100", Severity.Info, "Info text."),
                new Diagnostic("OXP0101", Severity.Warning, "Warning text."),
                new Diagnostic("OXP0102", Severity.Error, "Error text."),
            ])
        {
            Modifiers =
            [
                new ModifierResult("A::x", HookOutcome.Applied, null),
                new ModifierResult("A::y", HookOutcome.Applied, null),
                new ModifierResult("A::z", HookOutcome.Skipped, "flagged"),
                new ModifierResult("B::w", HookOutcome.Failed, "no such member"),
            ],
            Fields = [new FieldResult("A::f", HookOutcome.Applied, null), new FieldResult("A::g", HookOutcome.Failed, "exists")],
        };

        var lines = Lines(PatchLogBuilder.Build(Result(report), "P", _start, verifyWasOn: true));

        Assert.Contains("Modifiers: 2 applied, 1 skipped, 1 failed", lines);
        Assert.Contains("Fields: 1 applied, 0 skipped, 1 failed", lines);
        var infoAt = Array.IndexOf(lines, "[info] OXP0100 Info text.");
        Assert.True(infoAt > Array.IndexOf(lines, "Fields: 1 applied, 0 skipped, 1 failed"));
        Assert.Equal("[warning] OXP0101 Warning text.", lines[infoAt + 1]);
        Assert.Equal("[error] OXP0102 Error text.", lines[infoAt + 2]);
        Assert.Contains("0 of 0 hooks applied, 0 skipped, 0 failed, 1 warning", lines);
    }

    [Fact]
    public void A_dry_run_log_says_nothing_was_written_and_a_real_run_lists_each_written_file()
    {
        var report = Mixed() with { WrittenFiles = ["Assembly-CSharp_Original.dll", "Assembly-CSharp.dll"] };

        var real = Lines(PatchLogBuilder.Build(Result(report, PatchWriteMode.InPlace, @"C:\Game"), "P", _start, verifyWasOn: true));
        var dry = Lines(PatchLogBuilder.Build(Result(Mixed()), "P", _start, verifyWasOn: true));

        Assert.Equal("Mode: Patch", real[3]);
        var first = Array.IndexOf(real, "Written: Assembly-CSharp_Original.dll");
        Assert.True(first > 0);
        Assert.Equal("Written: Assembly-CSharp.dll", real[first + 1]);
        Assert.DoesNotContain(real, static line => line.StartsWith("Verify", StringComparison.Ordinal));
        Assert.Contains("Verify done, nothing written: 1 failed, 1 skipped", dry);
        Assert.DoesNotContain(dry, static line => line.StartsWith("Written:", StringComparison.Ordinal));
    }

    [Fact]
    public void A_result_summary_leads_the_written_files_and_a_failure_is_said_before_them()
    {
        var report = Mixed() with { WrittenFiles = ["Assembly-CSharp_Original.dll"] };

        var lines = Lines(PatchLogBuilder.Build(Result(report, PatchWriteMode.InPlace, @"C:\Game"), "P", _start, true, "The patched assemblies were not written (1 pristine *_Original.dll copy was made)", "'Assembly-CSharp.dll' is locked."));

        var failed = Array.IndexOf(lines, "Failed: 'Assembly-CSharp.dll' is locked.");
        Assert.True(failed > 0);
        Assert.Equal("The patched assemblies were not written (1 pristine *_Original.dll copy was made)", lines[failed + 1]);
        Assert.Equal("Written: Assembly-CSharp_Original.dll", lines[failed + 2]);
    }

    [Fact]
    public void The_log_is_deterministic_for_the_same_result()
    {
        var result = Result(Mixed() with { WrittenFiles = ["a.dll"] }, PatchWriteMode.InPlace, @"C:\Game");

        var first = PatchLogBuilder.Build(result, "P", _start, verifyWasOn: true);
        var second = PatchLogBuilder.Build(result, "P", _start, verifyWasOn: true);

        Assert.Equal(first, second);
        Assert.DoesNotContain('\r', first);
    }

    [Fact]
    public void The_elapsed_time_is_written_with_one_decimal_whatever_the_culture()
    {
        var culture = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("Elapsed: 71.5 s", Lines(PatchLogBuilder.Build(Result(new PatchReport([], []), seconds: 71.54), "P", _start, true))[^1]);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = culture;
        }
    }

    [Fact]
    public void Hook_names_with_newlines_or_brackets_cannot_break_the_one_line_per_fact_format()
    {
        var report = new PatchReport(
            [
                Hook(1, "Evil\r\n[applied] Fake (x.dll)", HookOutcome.Failed, "line one\nline two\ttabbed\u0001end"),
                Hook(2, "Sep\u2028arated", HookOutcome.Applied, assembly: "a\nb.dll"),
            ],
            [new Diagnostic("OXP0001", Severity.Warning, "multi\r\nline\r\nmessage")])
        {
            WrittenFiles = ["we\nird.dll"],
        };

        var log = PatchLogBuilder.Build(Result(report, PatchWriteMode.InPlace, "C:\\Game\nFolder"), "Proj\nName", _start, true, "Wrote 1 file to C:\\Game\nFolder", "bad\r\nthing");

        Assert.DoesNotContain('\r', log);
        Assert.DoesNotContain('\t', log);
        Assert.DoesNotContain('\u2028', log);
        Assert.DoesNotContain('\u0001', log);
        var lines = Lines(log);
        Assert.Contains("Project: Proj Name", lines);
        Assert.Contains("[failed] Evil [applied] Fake (x.dll): line one line two tabbed end", lines);
        Assert.Contains("[applied] Sep arated (a b.dll)", lines);
        Assert.Contains("[warning] OXP0001 multi line message", lines);
        Assert.Contains("Written: we ird.dll", lines);
        Assert.Contains("Wrote 1 file to C:\\Game Folder", lines);
        Assert.Contains("Failed: bad thing", lines);

        // Fixed line count: 5 header + 2 hooks + 2 counts + 1 diagnostic + failed + summary + 1 written + totals + elapsed.
        Assert.Equal(15, lines.Length);
    }

    [Fact]
    public void A_report_with_zero_hooks_still_gives_a_complete_log()
    {
        var lines = Lines(PatchLogBuilder.Build(Result(new PatchReport([], []), seconds: 0), "Empty", _start, verifyWasOn: false));

        Assert.Equal(
            [
                "Verify (nothing is written)",
                "Project: Empty",
                "Started: 2026-12-21T10:30:05+01:00",
                "ILVerify: off",
                "Modifiers: 0 applied, 0 skipped, 0 failed",
                "Fields: 0 applied, 0 skipped, 0 failed",
                "Verify done, nothing written",
                "0 of 0 hooks applied, 0 skipped, 0 failed, 0 warnings",
                "Elapsed: 0.0 s",
            ],
            lines);
    }

    [Fact]
    public void A_stopped_log_has_the_header_the_headline_and_the_written_files_but_no_hooks()
    {
        ImmutableArray<string> written = ["x_Original.dll", "x.dll"];

        var failed = Lines(PatchLogBuilder.BuildStopped(PatchWriteMode.InPlace, "P", _start, true, "Failed: boom", string.Empty, []));
        var cancelled = Lines(PatchLogBuilder.BuildStopped(PatchWriteMode.InPlace, "P", _start, false, "Cancelled after writing 1 file", "Cancelled after writing 1 file", written));
        var cancelledNotWritten = Lines(PatchLogBuilder.BuildStopped(PatchWriteMode.DryRun, "P", _start, false, "Cancelled", "The patched assemblies were not written", written));

        Assert.Equal(["Oxide Patcher patch log", "Project: P", "Started: 2026-12-21T10:30:05+01:00", "Mode: Patch", "ILVerify: requested", "Failed: boom"], failed);
        Assert.Equal("ILVerify: off", cancelled[4]);
        Assert.Equal(["Cancelled after writing 1 file", "Written: x_Original.dll", "Written: x.dll"], cancelled[5..]);
        Assert.Equal(["Cancelled", "The patched assemblies were not written", "Written: x_Original.dll", "Written: x.dll"], cancelledNotWritten[4..]);
        Assert.Equal("Verify (nothing is written)", cancelledNotWritten[0]);
    }

    [Theory]
    [InlineData(true, true, "ILVerify: on", "ILVerify: on", "ILVerify: requested")]
    [InlineData(true, false, "ILVerify: did not run", "ILVerify: on", "ILVerify: requested")]
    [InlineData(false, false, "ILVerify: off", "ILVerify: off", "ILVerify: off")]
    public void The_header_of_an_ended_run_says_ILVerify_was_on_only_when_it_ran(bool asked, bool ran, string finished, string running, string stopped)
    {
        var report = Mixed() with { Verification = ran ? new VerificationSummary(Checked: 1, NotFullyChecked: 0, RolledBackMethodsAreClean: true) : null };

        Assert.Equal(finished, Lines(PatchLogBuilder.Build(Result(report), "P", _start, verifyWasOn: asked))[3]);
        Assert.Equal(stopped, Lines(PatchLogBuilder.BuildStopped(PatchWriteMode.DryRun, "P", _start, asked, "Cancelled", string.Empty, []))[3]);
        Assert.Equal(running, Lines(new PatchLogBuilder.Running(PatchWriteMode.DryRun, "P", _start, asked).Text)[3]);
    }

    [Theory]
    [InlineData(0, 0, "0 of 0 hooks applied, 0 skipped, 0 failed, 0 warnings")]
    [InlineData(1, 1, "1 of 1 hook applied, 0 skipped, 0 failed, 1 warning")]
    [InlineData(2, 2, "2 of 2 hooks applied, 0 skipped, 0 failed, 2 warnings")]
    public void The_totals_line_says_hook_and_warning_in_the_singular_for_one(int hooks, int warnings, string expected)
    {
        var report = new PatchReport(
            [.. Enumerable.Range(1, hooks).Select(static n => Hook(n, $"H{n}", HookOutcome.Applied))],
            [.. Enumerable.Range(1, warnings).Select(static n => new Diagnostic($"OXP000{n}", Severity.Warning, "w"))]);

        Assert.Contains(expected, Lines(PatchLogBuilder.Build(Result(report), "P", _start, true)));
    }
}
