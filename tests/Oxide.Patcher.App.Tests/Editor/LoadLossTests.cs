using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// What the loader could not read is not in memory, so a save would take it out of the files: the first save that would do that asks first.
/// </summary>
public sealed class LoadLossTests : IDisposable
{
    private const string _question = "Part of the project could not be loaded and will not be in the saved files. Save anyway?";

    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeFilePickerService _picker = new();
    private readonly FakeWindowService _windows = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private static SimpleHook On(string name, string? baseName = null, string? category = null, int order = 0) =>
        HookChains.On(name, baseName, order) with { Category = category };

    private static HookId IdOf(string name) => On(name).Id;

    private string PathOf(params string[] parts) => _temp.Combine(["project", .. parts]);

    /// <summary>
    /// Writes the project, then gives the hook <paramref name="name"/> of a layer file a type the loader does not know, so that it is skipped.
    /// </summary>
    private async Task<ProjectSession> OpenWithSkippedHookAsync(Project project, string layerFile = "rust.opj", string name = "Broken")
    {
        _ = await EditorCorpus.OpenAsync(_temp, project, ct: Token);
        await SkipAsync(PathOf(layerFile), name);

        return await ProjectSession.OpenAsync(PathOf("game.opproj"), Token);
    }

    private static async Task SkipAsync(string path, string name)
    {
        var text = await File.ReadAllTextAsync(path, Token);
        var named = text.IndexOf($"\"name\": \"{name}\"", StringComparison.Ordinal);
        Assert.True(named >= 0);
        const string type = "\"type\": \"Simple\"";
        var at = text.LastIndexOf(type, named, StringComparison.Ordinal);
        Assert.True(at >= 0);
        await File.WriteAllTextAsync(path, string.Concat(text.AsSpan(0, at), "\"type\": \"Unknown\"", text.AsSpan(at + type.Length)), Token);
    }

    /// <summary>
    /// One hook the loader will skip and one clone whose category the open aligns.
    /// </summary>
    private static Project SkippedAndToAlign() =>
        HookChains.Project(On("A", category: "Player"), On("B", "A", "Other", 1), On("Broken", category: "Player", order: 2));

    private EditorViewModel Shell(ProjectSession session) =>
        new(session, _dialogs, _picker, _windows, new FakeGameAssemblyService(), new FakePatchRunner());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_the_question_leaves_every_file_byte_for_byte_the_same(bool throughClose)
    {
        var session = await OpenWithSkippedHookAsync(SkippedAndToAlign());
        Assert.Equal(1, session.CloneCategoriesAligned);
        var files = _temp.Snapshot();
        var bytes = await File.ReadAllBytesAsync(PathOf("rust.opj"), Token);
        using var editor = Shell(session);
        _dialogs.DetailsAnswer = false;

        await (throughClose ? editor.CloseCommand.ExecuteAsync(null) : editor.SaveCommand.ExecuteAsync(null));

        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal(("Save project", _question, "Save", "Cancel"), (question.Title, question.Message, question.Accept, question.Cancel));
        var lost = Assert.Single(question.Details);
        Assert.StartsWith("rust.opj: ", lost, StringComparison.Ordinal);
        Assert.Contains("'Broken'", lost, StringComparison.Ordinal);
        Assert.Equal(files, _temp.Snapshot());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(PathOf("rust.opj"), Token));
        Assert.True(session.IsDirty);
        Assert.Null(editor.Error);
        Assert.Empty(_windows.Closed);
    }

    [Fact]
    public async Task Once_confirmed_the_files_are_written_and_later_saves_do_not_ask()
    {
        var session = await OpenWithSkippedHookAsync(SkippedAndToAlign());
        using var editor = Shell(session);

        await editor.SaveCommand.ExecuteAsync(null);

        _ = Assert.Single(_dialogs.DetailQuestions);
        Assert.False(session.IsDirty);
        Assert.DoesNotContain("Broken", await File.ReadAllTextAsync(PathOf("rust.opj"), Token), StringComparison.Ordinal);

        session.Apply("rename", static project => project with { Name = "Renamed" });
        await editor.SaveCommand.ExecuteAsync(null);

        _picker.Answer(_temp.Combine("copy", "game.opproj"));
        await editor.SaveAsCommand.ExecuteAsync(null);

        _ = Assert.Single(_dialogs.DetailQuestions);
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task A_save_that_failed_after_the_answer_asks_again()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to replace a read-only file.");

        var session = await OpenWithSkippedHookAsync(SkippedAndToAlign());
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        File.SetAttributes(PathOf("rust.opj"), FileAttributes.ReadOnly);
        try
        {
            Assert.NotNull((await flow.SaveAsync(Token)).Error);
        }
        finally
        {
            File.SetAttributes(PathOf("rust.opj"), FileAttributes.Normal);
        }

        Assert.True((await flow.SaveAsync(Token)).Completed);
        Assert.Equal(2, _dialogs.DetailQuestions.Count);
    }

    [Fact]
    public async Task Save_as_of_a_bare_opj_asks_before_writing_a_project_without_the_hook()
    {
        var (_, path) = await EditorCorpus.OpenBareOpjAsync(_temp, ct: Token);
        var text = await File.ReadAllTextAsync(path, Token);
        const string valid = "\"ReturnBehavior\": 1";
        var at = text.IndexOf(valid, StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, string.Concat(text.AsSpan(0, at), "\"ReturnBehavior\": 2", text.AsSpan(at + valid.Length)), Token);
        var session = await ProjectSession.OpenAsync(path, Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _picker.Answer(_temp.Combine("out", "game.opproj"));
        _dialogs.DetailsAnswer = false;

        var refused = await flow.SaveAsync(Token);

        Assert.Equal(new SaveOutcome(false), refused);
        Assert.False(Directory.Exists(_temp.Combine("out")));
        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal(("Save project as", _question), (question.Title, question.Message));
        Assert.Contains("ModifyRefArg", Assert.Single(question.Details), StringComparison.Ordinal);

        _picker.Answer(_temp.Combine("out", "game.opproj"));
        _dialogs.DetailsAnswer = true;
        Assert.True((await flow.SaveAsAsync(Token)).Completed);
        Assert.True(File.Exists(_temp.Combine("out", "game.opproj")));
    }

    [Fact]
    public async Task A_layer_entry_the_project_file_would_lose_is_asked_about()
    {
        _ = await EditorCorpus.OpenAsync(_temp, ct: Token);
        var path = PathOf("game.opproj");
        var text = await File.ReadAllTextAsync(path, Token);
        Assert.Contains("\"path\": \"custom.opj\"", text, StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, text.Replace("\"path\": \"custom.opj\"", "\"pth\": \"custom.opj\"", StringComparison.Ordinal), Token);
        var session = await ProjectSession.OpenAsync(path, Token);
        var files = _temp.Snapshot();
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        _dialogs.DetailsAnswer = false;

        var outcome = await flow.SaveAsync(Token);

        Assert.Equal(new SaveOutcome(false), outcome);
        Assert.Equal(files, _temp.Snapshot());
        _ = Assert.Single(_dialogs.DetailQuestions);
    }

    [Fact]
    public async Task A_skipped_hook_of_a_read_only_layer_stays_in_its_file_so_nothing_is_asked()
    {
        var project = HookChains.Project([On("A")], [On("Broken", order: 1)]);
        project = project with { Layers = project.Layers.SetItem(1, project.Layers[1] with { ReadOnly = true }) };
        var session = await OpenWithSkippedHookAsync(project, "custom.opj");
        var bytes = await File.ReadAllBytesAsync(PathOf("custom.opj"), Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);

        Assert.True((await flow.SaveAsync(Token)).Completed);

        Assert.Empty(_dialogs.DetailQuestions);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(PathOf("custom.opj"), Token));
    }

    [Fact]
    public async Task A_layer_file_that_could_not_be_read_is_kept_by_a_save_so_nothing_is_asked()
    {
        _ = await EditorCorpus.OpenAsync(_temp, ct: Token);
        await File.WriteAllTextAsync(PathOf("custom.opj"), "not json", Token);
        var session = await ProjectSession.OpenAsync(PathOf("game.opproj"), Token);
        var flow = new ProjectSaveFlow(session, _dialogs, _picker);
        session.Apply("rename", static project => project with { Name = "Renamed" });

        Assert.True((await flow.SaveAsync(Token)).Completed);

        Assert.Empty(_dialogs.DetailQuestions);
        Assert.Equal("not json", await File.ReadAllTextAsync(PathOf("custom.opj"), Token));
        Assert.Contains("custom.opj", await File.ReadAllTextAsync(PathOf("game.opproj"), Token), StringComparison.Ordinal);
    }
}
