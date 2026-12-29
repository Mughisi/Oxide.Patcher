using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The shape of the flow's outcome and its argument checks. The prompts, the pickers and the files are tested through the editor in <see cref="EditorViewModelTests"/>.
/// </summary>
public sealed class ProjectSaveFlowTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeFilePickerService _picker = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Rejects_null_arguments()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ct: Token);

        Assert.Throws<ArgumentNullException>(() => new ProjectSaveFlow(null!, _dialogs, _picker));
        Assert.Throws<ArgumentNullException>(() => new ProjectSaveFlow(session, null!, _picker));
        Assert.Throws<ArgumentNullException>(() => new ProjectSaveFlow(session, _dialogs, null!));
    }

    [Fact]
    public async Task Backing_out_is_not_completed_and_not_an_error()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);

        _picker.Answer(null);
        Assert.Equal(new SaveOutcome(false), await flow.SaveAsAsync(Token));

        _picker.Answer(null);
        Assert.Equal(new SaveOutcome(false), await flow.ExportLegacyAsync(Token));
    }

    [Fact]
    public async Task A_wrong_extension_is_an_error_outcome_that_writes_nothing()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);

        _picker.Answer(_temp.Combine("out", "game.txt"));
        var saved = await flow.SaveAsAsync(Token);
        _picker.Answer(_temp.Combine("out", "game.txt"));
        var exported = await flow.ExportLegacyAsync(Token);

        Assert.False(saved.Completed);
        Assert.Equal("A project is saved as .opproj: choose a file name that ends in .opproj.", saved.Error);
        Assert.False(exported.Completed);
        Assert.Equal("A legacy project is exported as .opj: choose a file name that ends in .opj.", exported.Error);
        Assert.False(Directory.Exists(_temp.Combine("out")));
        Assert.Empty(_dialogs.Confirmations);
    }

    [Fact]
    public async Task A_save_and_an_export_that_worked_are_completed_without_error()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);

        var saved = await flow.SaveAsync(Token);
        _picker.Answer(_temp.Combine("out", "Corpus.opj"));
        var exported = await flow.ExportLegacyAsync(Token);

        Assert.Equal(new SaveOutcome(true), saved);
        Assert.Equal(new SaveOutcome(true, Notice: "Exported Corpus.opj"), exported);
        Assert.True(File.Exists(_temp.Combine("out", "Corpus.opj")));
    }

    [Fact]
    public async Task An_export_with_nothing_to_say_shows_no_dialog_and_the_notice_names_the_file()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(_temp.Combine("out", "rust.opj"));

        var outcome = await flow.ExportLegacyAsync(Token);

        Assert.Equal(new SaveOutcome(true, Notice: "Exported rust.opj"), outcome);
        Assert.NotEmpty(session.LoadDiagnostics);
        Assert.Empty(_dialogs.DetailQuestions);
        Assert.Empty(_dialogs.DetailDialogs);
        Assert.Empty(_dialogs.Errors);
    }

    [Fact]
    public async Task A_clone_written_without_its_link_is_listed()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ProjectWithAnUnlinkedClone(), ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(_temp.Combine("out", "rust.opj"));
        var diagnostics = await session.ExportLegacyAsync(_temp.Combine("diagnostics", "rust.opj"), Token);

        var outcome = await flow.ExportLegacyAsync(Token);

        var note = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.LegacyExportCloneUnlinked, note.Code);
        var dialog = Assert.Single(_dialogs.DetailDialogs);
        Assert.Equal("Export as legacy .opj", dialog.Title);
        Assert.Equal("The file was written. 1 hook was written differently.", dialog.Message);
        Assert.Equal([note.Message], dialog.Details);
        Assert.Equal(new SaveOutcome(true, Notice: "Exported rust.opj"), outcome);
    }

    [Fact]
    public async Task Left_out_hooks_come_first()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ProjectWithAnUnlinkedClone(leftOut: 2), ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(_temp.Combine("out", "rust.opj"));
        var diagnostics = await session.ExportLegacyAsync(_temp.Combine("diagnostics", "rust.opj"), Token);

        _ = await flow.ExportLegacyAsync(Token);

        // The writer reports the clone before the hooks of the second assembly; the dialog puts what is missing first.
        Assert.Equal(
            [DiagnosticCodes.LegacyExportCloneUnlinked, DiagnosticCodes.LegacyExportHookSkipped, DiagnosticCodes.LegacyExportHookSkipped],
            diagnostics.Select(static d => d.Code));
        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal("2 hooks will be left out and 1 written differently. Export anyway?", question.Message);
        Assert.Equal([diagnostics[1].Message, diagnostics[2].Message, diagnostics[0].Message], question.Details);
        Assert.Empty(_dialogs.DetailDialogs);
    }

    [Theory]
    [InlineData(1, "1 hook will be left out. Export anyway?")]
    [InlineData(2, "2 hooks will be left out. Export anyway?")]
    public async Task Only_left_out_hooks_are_counted_on_their_own(int leftOut, string expected)
    {
        var project = new Project("Corpus", @"C:\Game\Managed", null, [new Layer("base", LayerRole.Base, false, "build-1", [LeftOutManifest(leftOut)])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(_temp.Combine("out", "rust.opj"));

        _ = await flow.ExportLegacyAsync(Token);

        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal(("Export as legacy .opj", expected, "Export", "Cancel"), (question.Title, question.Message, question.Accept, question.Cancel));
        Assert.Equal(leftOut, question.Details.Count);
        Assert.Empty(_dialogs.DetailDialogs);
    }

    [Fact]
    public async Task The_status_bar_keeps_the_short_form()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ProjectWithAnUnlinkedClone(leftOut: 2), ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(_temp.Combine("out", "rust.opj"));

        var outcome = await flow.ExportLegacyAsync(Token);

        // The reasons are in the question only.
        Assert.Equal(new SaveOutcome(true, Notice: "2 hooks could not be written in the old format: Left1, Left2"), outcome);
    }

    [Fact]
    public async Task A_failed_export_shows_only_its_error()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ProjectWithAnUnlinkedClone(leftOut: 2), ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        await File.WriteAllTextAsync(_temp.Combine("blocker"), "a file, not a folder", Token);
        _picker.Answer(Path.Combine(_temp.Combine("blocker"), "rust.opj"));

        var outcome = await flow.ExportLegacyAsync(Token);

        Assert.False(outcome.Completed);
        Assert.StartsWith("Could not save: ", outcome.Error, StringComparison.Ordinal);
        Assert.Null(outcome.Notice);
        Assert.Empty(_dialogs.DetailDialogs);
        Assert.Empty(_dialogs.Errors);
    }

    [Fact]
    public async Task A_disabled_hook_is_listed_as_left_out_and_counted()
    {
        var project = new Project("Corpus", @"C:\Game\Managed", null,
            [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(EditorCorpus.Main, [EditorCorpus.PlayerHurt with { Disabled = true }, EditorCorpus.PlayerKilled], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(_temp.Combine("out", "rust.opj"));

        var outcome = await flow.ExportLegacyAsync(Token);

        Assert.DoesNotContain("OnPlayerHurt", await File.ReadAllTextAsync(_temp.Combine("out", "rust.opj"), Token), StringComparison.Ordinal);
        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.False(question.Message.StartsWith("Part", StringComparison.Ordinal), string.Join(" / ", question.Details));
        Assert.Equal("1 hook will be left out. Export anyway?", question.Message);
        Assert.Equal(["Hook 'OnPlayerHurt' is not in the exported legacy file: it is disabled."], question.Details);
        Assert.Equal(new SaveOutcome(true, Notice: "1 hook was left out: OnPlayerHurt"), outcome);

        // Asked once: the list is not shown again after the write.
        Assert.Empty(_dialogs.DetailDialogs);
    }

    [Fact]
    public async Task A_disabled_hook_that_shares_its_name_with_an_enabled_one_is_listed_as_left_out()
    {
        // The custom layer renames a hook of the base layer to the name of a disabled one: the list of hooks keeps one hook per name, the higher one.
        var disabled = EditorCorpus.Simple("Twin", EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt) with { Disabled = true };
        var other = EditorCorpus.Simple("Other", EditorCorpus.Main, "ServerMgr", EditorCorpus.Init);
        var project = new Project("Corpus", @"C:\Game\Managed", null,
        [
            new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(EditorCorpus.Main, [disabled, other], [], [])]),
            new Layer("custom", LayerRole.Custom, false, "build-1", [new Manifest(EditorCorpus.Main, [other with { Name = "Twin" }], [], [])]),
        ]);
        var session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);
        Assert.DoesNotContain(session.Listing.Manifests.SelectMany(static m => m.Hooks), static h => h.Hook.Disabled);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(_temp.Combine("out", "rust.opj"));

        var outcome = await flow.ExportLegacyAsync(Token);

        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal("1 hook will be left out. Export anyway?", question.Message);
        Assert.Equal(["Hook 'Twin' is not in the exported legacy file: it is disabled."], question.Details);
        Assert.Equal(new SaveOutcome(true, Notice: "1 hook was left out: Twin"), outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_left_out_hook_is_asked_about_before_anything_is_written(bool disabled)
    {
        // A hook that is switched off, or one that counts the original body behind an earlier hook, which the old format cannot say.
        var hook = disabled
            ? EditorCorpus.PlayerKilled with { Disabled = true }
            : EditorCorpus.PlayerKilled with { IndexBase = IndexBase.Original, Order = 1 };
        var project = new Project("Corpus", @"C:\Game\Managed", null,
            [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(EditorCorpus.Main, [EditorCorpus.PlayerHurt, hook], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(_temp.Combine("out", "rust.opj"));
        _dialogs.DetailsAnswer = false;

        var outcome = await flow.ExportLegacyAsync(Token);

        Assert.Equal(new SaveOutcome(false), outcome);
        Assert.False(Directory.Exists(_temp.Combine("out")));
        Assert.Contains("'OnPlayerKilled' is not in", Assert.Single(Assert.Single(_dialogs.DetailQuestions).Details), StringComparison.Ordinal);
        Assert.Empty(_dialogs.DetailDialogs);
    }

    [Fact]
    public async Task Disabled_hooks_count_with_the_other_left_out_hooks()
    {
        var project = ProjectWithAnUnlinkedClone(leftOut: 1);
        var off = EditorCorpus.Simple("Off", EditorCorpus.Main, "ServerMgr", EditorCorpus.Init) with { Disabled = true };
        var custom = project.Layers[1];
        var session = await EditorCorpus.OpenAsync(
            _temp,
            project with { Layers = project.Layers.SetItem(1, custom with { Manifests = [custom.Manifests[0] with { Hooks = [.. custom.Manifests[0].Hooks, off] }] }) },
            ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(_temp.Combine("out", "rust.opj"));

        var outcome = await flow.ExportLegacyAsync(Token);

        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal("2 hooks will be left out and 1 written differently. Export anyway?", question.Message);
        Assert.Equal(3, question.Details.Count);
        Assert.StartsWith("Hook 'Left1' is not in", question.Details[0], StringComparison.Ordinal);
        Assert.Equal("Hook 'Off' is not in the exported legacy file: it is disabled.", question.Details[1]);
        Assert.StartsWith("Hook 'C' is in", question.Details[2], StringComparison.Ordinal);
        Assert.Empty(_dialogs.DetailDialogs);
        Assert.Equal(new SaveOutcome(true, Notice: "2 hooks were left out: Left1, Off"), outcome);
    }

    [Fact]
    public async Task A_layer_that_did_not_load_is_asked_about_before_anything_is_written()
    {
        _ = await EditorCorpus.OpenAsync(_temp, ct: Token);
        File.Delete(_temp.Combine("project", "custom.opj"));
        var session = await ProjectSession.OpenAsync(_temp.Combine("project", "game.opproj"), Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(_temp.Combine("out", "rust.opj"));
        _dialogs.DetailsAnswer = false;

        var outcome = await flow.ExportLegacyAsync(Token);

        Assert.Equal(new SaveOutcome(false), outcome);
        Assert.False(Directory.Exists(_temp.Combine("out")));
        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal(("Export as legacy .opj", "Export", "Cancel"), (question.Title, question.Accept, question.Cancel));
        Assert.Equal("Part of the project could not be loaded, or was dropped because of a clash, and will not be in the file. Export anyway?", question.Message);
        var lost = Assert.Single(question.Details);
        Assert.StartsWith("Not in the exported legacy file: ", lost, StringComparison.Ordinal);
        Assert.Contains("custom.opj", lost, StringComparison.Ordinal);
        Assert.Empty(_dialogs.DetailDialogs);
    }

    [Fact]
    public async Task A_hook_the_load_skipped_stays_in_the_opened_file_unless_the_user_accepts_the_loss()
    {
        var path = await WriteBareOpjWithARetiredHookAsync();
        var bytes = await File.ReadAllBytesAsync(path, Token);
        var session = await ProjectSession.OpenAsync(path, Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(path);
        _dialogs.DetailsAnswer = false;

        var refused = await flow.ExportLegacyAsync(Token);

        Assert.Equal(new SaveOutcome(false), refused);
        Assert.Equal("Replace file", Assert.Single(_dialogs.Confirmations).Title);
        Assert.Contains("ModifyRefArg", Assert.Single(Assert.Single(_dialogs.DetailQuestions).Details), StringComparison.Ordinal);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, Token));
        Assert.False(File.Exists(path + ".bak"));

        _picker.Answer(path);
        _dialogs.DetailsAnswer = true;
        var accepted = await flow.ExportLegacyAsync(Token);

        // The user has seen the list: it is not shown a second time.
        Assert.Equal(new SaveOutcome(true, Notice: "Exported Rust.opj, but not everything in the project is in it"), accepted);
        Assert.Empty(_dialogs.DetailDialogs);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path + ".bak", Token));
    }

    [Fact]
    public async Task A_hook_dropped_for_its_name_is_asked_about_with_everything_else_that_is_left_out()
    {
        var renamed = EditorCorpus.PlayerHurt with { Name = EditorCorpus.PlayerKilled.Name };
        var off = EditorCorpus.ServerInit with { Disabled = true };
        var project = new Project("Corpus", @"C:\Game\Managed", null,
        [
            new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(EditorCorpus.Main, [EditorCorpus.PlayerHurt, EditorCorpus.PlayerKilled, off], [], [])]),
            new Layer("custom", LayerRole.Custom, false, "build-1", [new Manifest(EditorCorpus.Main, [renamed], [], [])]),
        ]);
        var session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(_temp.Combine("out", "rust.opj"));

        var outcome = await flow.ExportLegacyAsync(Token);

        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal("Part of the project could not be loaded, or was dropped because of a clash, and will not be in the file. 1 hook will also be left out. Export anyway?", question.Message);
        var dropped = Assert.Single(session.Resolved.Diagnostics, static d => d.Code == DiagnosticCodes.DuplicateEffectiveHookName);
        Assert.Equal(["Not in the exported legacy file: " + dropped.Message, "Hook 'InitOxide' is not in the exported legacy file: it is disabled."], question.Details);
        Assert.Equal(new SaveOutcome(true, Notice: "1 hook was left out: InitOxide"), outcome);
        Assert.Empty(_dialogs.DetailDialogs);
    }

    [Theory]
    [InlineData(@"\\server\share\Managed", "", 0)]
    [InlineData("", @"\\server\share\hooks.opj", 1)]
    public async Task A_network_path_is_asked_about_only_when_it_is_a_layer_that_was_not_loaded(string targetDirectory, string layerPath, int questions)
    {
        Directory.CreateDirectory(_temp.Combine("project"));
        var path = _temp.Combine("project", "game.opproj");
        var layers = layerPath.Length == 0 ? string.Empty : $$"""{ "path": {{System.Text.Json.JsonSerializer.Serialize(layerPath)}} }""";
        await File.WriteAllTextAsync(path, $$"""{ "schema": 1, "name": "Corpus", "targetDirectory": {{System.Text.Json.JsonSerializer.Serialize(targetDirectory)}}, "layers": [ {{layers}} ] }""", Token);
        var session = await ProjectSession.OpenAsync(path, Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(_temp.Combine("out", "rust.opj"));

        _ = await flow.ExportLegacyAsync(Token);

        Assert.Contains(session.LoadDiagnostics, static d => d.Code == DiagnosticCodes.NetworkLayerPathRefused);
        Assert.Equal(questions, _dialogs.DetailQuestions.Count);
    }

    /// <summary>
    /// The corpus as one legacy file in which the first Simple hook has the retired return behavior, which the reader skips.
    /// </summary>
    private async Task<string> WriteBareOpjWithARetiredHookAsync()
    {
        var (_, path) = await EditorCorpus.OpenBareOpjAsync(_temp, ct: Token);
        var text = await File.ReadAllTextAsync(path, Token);
        const string valid = "\"ReturnBehavior\": 1";
        var at = text.IndexOf(valid, StringComparison.Ordinal);
        Assert.True(at >= 0);
        await File.WriteAllTextAsync(path, string.Concat(text.AsSpan(0, at), "\"ReturnBehavior\": 2", text.AsSpan(at + valid.Length)), Token);

        return path;
    }

    /// <summary>
    /// A clone in the custom layer of a hook of the base layer, with another hook of the method between them, which the legacy file can only hold without the link; with
    /// <paramref name="leftOut"/> above zero, also that many hooks of a second assembly that the file cannot hold at all.
    /// </summary>
    private static Project ProjectWithAnUnlinkedClone(int leftOut = 0)
    {
        SimpleHook Hook(string name, int index, int order = 0) =>
            EditorCorpus.Simple(name, EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt) with { InjectionIndex = index, Order = order };

        return new Project("Corpus", @"C:\Game\Managed", null,
        [
            new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(EditorCorpus.Main, [Hook("A", 0), Hook("B", 5, 1)], [], []), LeftOutManifest(leftOut)]),
            new Layer("custom", LayerRole.Custom, false, "build-1", [new Manifest(EditorCorpus.Main, [Hook("C", 9) with { BaseHookName = "A" }], [], [])]),
        ]);
    }

    /// <summary>
    /// Hooks named Left1, Left2 and so on that count the original method body behind an earlier hook of the method (First, which is written): the legacy format cannot say that.
    /// Empty for a count of zero.
    /// </summary>
    private static Manifest LeftOutManifest(int count)
    {
        SimpleHook Hook(string name, int order) => EditorCorpus.Simple(name, EditorCorpus.Other, "BaseNetworkable", EditorCorpus.Init) with { Order = order };

        return new Manifest(
            EditorCorpus.Other,
            count == 0 ? [] : [Hook("First", 0), .. Enumerable.Range(1, count).Select(i => Hook($"Left{i}", i) with { IndexBase = IndexBase.Original })],
            [],
            []);
    }

    [Fact]
    public async Task Declining_the_replacement_of_a_layer_file_is_not_completed_and_not_an_error()
    {
        var (session, _) = await EditorCorpus.OpenBareOpjAsync(_temp, ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        Directory.CreateDirectory(_temp.Combine("target"));
        await File.WriteAllTextAsync(_temp.Combine("target", "Rust.opj"), "SOMEONE ELSE'S LAYER", Token);
        _picker.Answer(_temp.Combine("target", "game.opproj"));
        _dialogs.ConfirmAnswer = false;

        var outcome = await flow.SaveAsAsync(Token);

        Assert.Equal(new SaveOutcome(false), outcome);
        Assert.Equal("Replace layer files", Assert.Single(_dialogs.Confirmations).Title);
    }

    [Fact]
    public async Task A_cancelled_token_reaches_the_caller_which_decides_what_it_means()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ct: Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        _picker.Answer(_temp.Combine("out", "Corpus.opj"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flow.ExportLegacyAsync(cts.Token));
    }
}
