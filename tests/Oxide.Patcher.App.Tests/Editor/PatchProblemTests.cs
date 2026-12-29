using System.Collections.Immutable;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.App.ViewModels.Patching;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The rows of the Problems tab, and the texts of the panel the view-model of the patch run has for it.
/// </summary>
public sealed class PatchProblemTests : IDisposable
{
    private const string _because = " This hook could not be verified.";
    private const string _putBack = "A method with an error is put back to its original code, so nothing broken is written.";
    private const string _modifiersNotChecked = "Methods that only a modifier changed were not checked.";
    private const string _notVerifiedO = "C::O was not verified, its hooks are kept: no reference.";

    private readonly TempDirectory _temp = new();
    private readonly FakePatchRunner _runner = new();

    public void Dispose() => _temp.Dispose();

    private static HookId Id(string name) => new(name);

    private static HookResult Applied(string name) => new(Id(name), name, HookOutcome.Applied, null, "Game.dll");

    private static HookResult Skipped(string name, string? reason = "it is flagged") => new(Id(name), name, HookOutcome.Skipped, reason, "Game.dll");

    private static HookResult Failed(string name, string reason, string? causedBy = null) =>
        new(Id(name), name, HookOutcome.Failed, reason, "Game.dll") { CausedBy = causedBy is null ? null : Id(causedBy) };

    private static ImmutableArray<PatchProblem> Of(IEnumerable<HookResult> hooks, params Diagnostic[] diagnostics) =>
        PatchProblems.Of(new PatchReport([.. hooks], [.. diagnostics]), static id => id.Value == "Elsewhere" ? "Elsewhere" : null);

    [Fact]
    public void The_hooks_at_fault_come_first_then_the_ones_they_took_along_then_the_skipped_then_the_rest()
    {
        var rows = Of(
            [
                Skipped("SkippedOne"),
                Failed("Taken", "Not applied because of CulpritOne.", "CulpritOne"),
                Failed("CulpritOne", "This hook breaks it.", "CulpritOne"),
                Applied("Fine"),
                Failed("Missing", "No such method."),
                Failed("Clone", "its base hook 'Missing' was not applied (failed)", "Missing"),
                Skipped("SkippedTwo"),
            ],
            new Diagnostic("OXP1", Severity.Warning, "First other."),
            new Diagnostic("OXP2", Severity.Error, "Second other."));

        Assert.Equal(["CulpritOne", "Missing", "Taken", "Clone", "SkippedOne", "SkippedTwo", "OXP1", "OXP2"], rows.Select(static row => row.Title));
        Assert.Equal(
            [
                PatchProblemKind.AtFault, PatchProblemKind.AtFault,
                PatchProblemKind.BecauseOfAnother, PatchProblemKind.BecauseOfAnother,
                PatchProblemKind.Skipped, PatchProblemKind.Skipped,
                PatchProblemKind.Other, PatchProblemKind.Other,
            ],
            rows.Select(static row => row.Kind));
        Assert.Equal([false, true], rows.TakeLast(2).Select(static row => row.IsError));
    }

    [Fact]
    public void The_action_fixes_the_hook_at_fault_and_opens_any_other()
    {
        var rows = Of(
            [
                Failed("Culprit", "This hook breaks it.", "Culprit"),
                Failed("Unknown", "Which of them causes it could not be determined."),
                Failed("Taken", "Not applied.", "Culprit"),
                Skipped("Off"),
            ],
            new Diagnostic("OXP1", Severity.Warning, "About no hook."),
            new Diagnostic("OXP2", Severity.Warning, "About an applied hook.", Id("Elsewhere")));

        Assert.Equal(["Fix in editor", "Fix in editor", "Open hook", "Open hook", null, "Open hook"], rows.Select(static row => row.ActionText));
        Assert.Equal([Id("Culprit"), Id("Unknown"), Id("Taken"), Id("Off"), null, Id("Elsewhere")], rows.Select(static row => row.Hook));
        Assert.Equal("Elsewhere", rows[^1].Title);
    }

    [Fact]
    public void A_hook_that_another_took_along_is_told_nothing_is_wrong_with_it()
    {
        var rows = Of(
            [
                Failed("Culprit", "This hook breaks it.", "Culprit"),
                Failed("Taken", "Not applied because hook 'Culprit' on the same method failed verification, so C::M keeps its original code.", "Culprit"),
                Failed("Clone", "its base hook 'Culprit' was not applied (failed)", "Culprit"),
                Skipped("Off", null),
            ]);

        Assert.Equal("This hook breaks it.", rows[0].Text);
        Assert.Equal("Not applied because hook 'Culprit' on the same method failed verification, so C::M keeps its original code." + _because, rows[1].Text);
        Assert.Equal("its base hook 'Culprit' was not applied (failed)." + _because, rows[2].Text);
        Assert.Equal("Skipped", rows[3].Text);
    }

    [Fact]
    public void A_diagnostic_that_repeats_a_listed_reason_is_not_listed_twice_and_a_note_stays_in_the_log()
    {
        var rows = Of(
            [Failed("Broken", "No such\nmethod."), Skipped("Off"), Applied("Fine")],
            new Diagnostic("OXP1", Severity.Error, "No such\nmethod.", Id("Broken"), "Game.dll"),
            new Diagnostic("OXP2", Severity.Warning, "Hook 'Off' is ignored: it is flagged.", Id("Off"), "Game.dll"),
            new Diagnostic("OXP3", Severity.Warning, "Field 'C::F' is not added, it is flagged."),
            new Diagnostic("OXP4", Severity.Error, "C::M still has 1 error after its hooks were rolled back.", Id("Broken"), "Game.dll"),
            new Diagnostic("OXP5", Severity.Info, "Verified 867 methods."),
            new Diagnostic("OXP6", Severity.Warning, "C::N was not verified, its hooks are kept.", Id("Fine"), "Game.dll"));

        Assert.Equal(["Broken", "Off", "OXP3", "Broken", "Fine"], rows.Select(static row => row.Title));
        Assert.Equal("No such method.", rows[0].Text);
        Assert.Equal("Field 'C::F' is not added, it is flagged.", rows[2].Text);
        Assert.StartsWith("C::M still has 1 error", rows[3].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_report_without_problems_has_no_rows() =>
        Assert.Empty(Of([Applied("Fine")], new Diagnostic("OXP5", Severity.Info, "Verified 1 method.")));

    // ------------------------------------------------------------------------------------------------------------------------ the view-model

    private async Task<PatchRunViewModel> CreateAsync(bool verifyWhenPatching = true)
    {
        var folder = _temp.Combine("game");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "Oxide.Core.dll"), [0]);
        var project = EditorCorpus.Project() with { TargetDirectory = folder, VerifyWhenPatching = verifyWhenPatching };
        var session = await EditorCorpus.OpenAsync(_temp, project, ct: TestContext.Current.CancellationToken);
        var dialogs = new FakeDialogService();

        return new PatchRunViewModel(session, _runner, dialogs, new FakeGameAssemblyService(), static handler => new SynchronousProgress(handler));
    }

    private static PatchRunResult Result(IEnumerable<HookResult> hooks, params Diagnostic[] diagnostics) => Result(null, hooks, diagnostics);

    private static PatchRunResult Result(VerificationSummary? verification, IEnumerable<HookResult> hooks, params Diagnostic[] diagnostics) =>
        new(new PatchReport([.. hooks], [.. diagnostics]) { Verification = verification }, TimeSpan.FromSeconds(1));

    [Fact]
    public async Task The_problem_rows_and_the_summary_follow_the_run()
    {
        using var vm = await CreateAsync();
        Assert.Empty(vm.ProblemRows);
        Assert.Equal(string.Empty, vm.PanelSummary);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        var gate = new TaskCompletionSource<PatchRunResult>();
        IProgress<PatchProgress>? report = null;
        _runner.OnRun = (_, progress, ct) =>
        {
            report = progress;

            return gate.Task.WaitAsync(ct);
        };
        var run = vm.RunCommand.ExecuteAsync(null);
        Assert.Equal("Starting...", vm.PanelSummary);
        report!.Report(new PatchProgress("Applying hooks", 12, 54));
        Assert.Equal("Patch running: Applying hooks (12 of 54)", vm.PanelSummary);

        gate.SetResult(Result([Failed("A", "boom"), Failed("B", "bang"), Skipped("C"), Applied("D")]));
        await run;
        Assert.Equal("Patch done: 2 failed, 1 skipped", vm.PanelSummary);
        Assert.Equal(vm.ResultSummary, vm.ResultNote);
        Assert.Equal(["A", "B", "C"], vm.ProblemRows.Select(static row => row.Title));
        Assert.Contains(nameof(PatchRunViewModel.PanelSummary), changed);
        Assert.Contains(nameof(PatchRunViewModel.ProblemRows), changed);

        _runner.OnRun = null;
        _runner.Result = Result([Skipped("C")]);
        await vm.VerifyCommand.ExecuteAsync(null);
        Assert.Equal("Verify done, nothing written: 1 skipped", vm.PanelSummary);
        Assert.Equal("Verify done, nothing written: 1 skipped", vm.ResultSummary);
        Assert.Equal(string.Empty, vm.ResultNote);
        Assert.Contains(nameof(PatchRunViewModel.ResultNote), changed);

        _runner.Result = Result([Applied("D")]);
        await vm.VerifyCommand.ExecuteAsync(null);
        Assert.Equal("Verify done, nothing written: no problems", vm.PanelSummary);
        Assert.Empty(vm.ProblemRows);

        _runner.Result = new PatchRunResult(new PatchReport([], []) { OtherProblems = 3 }, TimeSpan.FromSeconds(1));
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal("Patch done: 3 problems", vm.PanelSummary);

        _runner.Result = new PatchRunResult(new PatchReport([Failed("A", "boom")], []) { OtherProblems = 1 }, TimeSpan.FromSeconds(1));
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal("Patch done: 1 failed, 1 other problem", vm.PanelSummary);

        _runner.Result = Result([Applied("D")], new Diagnostic("OXP1", Severity.Warning, "Something is off."));
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal("Patch done: 1 warning", vm.PanelSummary);

        _runner.OnRun = static (_, _, _) => throw new InvalidOperationException("The engine broke.");
        await vm.VerifyCommand.ExecuteAsync(null);
        Assert.Equal("Verify failed.", vm.PanelSummary);
        Assert.Empty(vm.ProblemRows);
    }

    [Fact]
    public async Task The_ILVerify_text_lists_the_rejected_methods_and_what_could_not_be_verified()
    {
        using var vm = await CreateAsync();
        Assert.Equal("Runs when you press Verify, and with every patch unless it is off in Project settings.", vm.VerifierText);

        var rejected = DiagnosticCodes.VerifierRejectedMethod;
        _runner.Result = Result(
            new VerificationSummary(Checked: 3, NotFullyChecked: 1, RolledBackMethodsAreClean: false),
            [
                Failed("Culprit", "This hook makes C::M invalid. At `pop`.", "Culprit"),
                Failed("Taken", "Not applied because hook 'Culprit' failed.", "Culprit"),
                Failed("First", "C::N is invalid with its hooks."),
                Failed("Second", "C::N is invalid with its hooks."),
                Failed("Missing", "No such method."),
            ],
            new Diagnostic(rejected, Severity.Error, "This hook makes C::M invalid. At `pop`.", Id("Culprit"), "Game.dll"),
            new Diagnostic(rejected, Severity.Error, "Not applied because hook 'Culprit' failed.", Id("Taken"), "Game.dll"),
            new Diagnostic(rejected, Severity.Error, "C::N is invalid with its hooks.", Id("First"), "Game.dll"),
            new Diagnostic(rejected, Severity.Error, "C::N is invalid with its hooks.", Id("Second"), "Game.dll"),
            new Diagnostic(DiagnosticCodes.VerifierErrorsRemainAfterRollback, Severity.Error, "C::N still has 1 error.", Id("First"), "Game.dll"),
            new Diagnostic(DiagnosticCodes.MethodNotVerified, Severity.Warning, "C::O was not verified, its hooks are kept: no reference."));
        await vm.VerifyCommand.ExecuteAsync(null);

        Assert.Equal(
            "Culprit: This hook makes C::M invalid. At `pop`.\n\n"
            + "C::N is invalid with its hooks.\n\n"
            + "C::N still has 1 error.\n\n"
            + "3 other hooked methods checked: 0 errors\n\n"
            + "C::O was not verified, its hooks are kept: no reference.",
            vm.VerifierText);
    }

    [Fact]
    public async Task The_ILVerify_text_says_when_it_did_not_run()
    {
        using var vm = await CreateAsync(verifyWhenPatching: false);
        _runner.Result = Result([Applied("D")]);

        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal("ILVerify was off for this patch. Turn it on in Project settings, or press Verify.", vm.VerifierText);

        // Verification was asked for and the report has none: an assembly could not be serialised, or the run ended earlier.
        await vm.VerifyCommand.ExecuteAsync(null);
        Assert.Equal("ILVerify did not run, so no method was checked. The Patch log says why.", vm.VerifierText);
    }

    [Theory]
    [InlineData(2, 0, true, false, "Every other changed method: 0 errors", _putBack)]
    [InlineData(2, 0, true, true, "2 hooked methods checked: 0 errors", _modifiersNotChecked)]
    [InlineData(1, 1, true, false, "1 hooked method checked: 0 errors", _notVerifiedO)]
    [InlineData(0, 1, true, false, "No hooked method was checked completely.", _notVerifiedO)]
    [InlineData(0, 0, true, false, "No method had a hook to check.", _putBack)]
    [InlineData(0, 0, true, true, "No method had a hook to check.", _modifiersNotChecked)]
    [InlineData(2, 0, false, false, "Every other changed method: 0 errors", null)]
    public void The_ILVerify_text_says_0_errors_only_about_what_was_checked(int isChecked, int notFully, bool clean, bool modifier, string first, string? second)
    {
        var report = new PatchReport([Applied("D")], notFully > 0 ? [new Diagnostic(DiagnosticCodes.MethodNotVerified, Severity.Warning, _notVerifiedO)] : [])
        {
            Verification = new VerificationSummary(isChecked, notFully, clean),
            Modifiers = modifier ? [new ModifierResult("C::F", HookOutcome.Applied, null)] : [new ModifierResult("C::G", HookOutcome.Failed, "gone")],
        };

        Assert.Equal(second is null ? first : first + "\n\n" + second, PatchProblems.VerifierText(report));
    }

    [Theory]
    [InlineData(1, "No other hooked method was checked completely.")]
    [InlineData(0, _putBack)]
    public void The_ILVerify_text_after_a_rejection_says_nothing_of_others_it_did_not_check(int notFully, string line)
    {
        var report = new PatchReport(
            [Failed("Culprit", "This hook breaks it.", "Culprit")],
            [new Diagnostic(DiagnosticCodes.VerifierRejectedMethod, Severity.Error, "This hook breaks it.", Id("Culprit"), "Game.dll")])
        {
            Verification = new VerificationSummary(Checked: 0, notFully, RolledBackMethodsAreClean: true),
        };

        Assert.Equal("Culprit: This hook breaks it.\n\n" + line, PatchProblems.VerifierText(report));
    }

    private sealed class SynchronousProgress(Action<PatchProgress> handler) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => handler(value);
    }
}
