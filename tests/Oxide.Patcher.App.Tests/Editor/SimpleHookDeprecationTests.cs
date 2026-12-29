using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Projects;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The deprecation fields of the Simple hook editor, the "deprecated" mark of the hook list row and the conversion that drops the notice.
/// </summary>
public sealed class SimpleHookDeprecationTests : IDisposable
{
    private const string _plainConversion = "This hook's argument settings are removed. You can undo this.";

    // 2027-01-01 plus 60 days: January has 31, February 28.
    private static readonly DateTimeOffset _now = new(2027, 1, 1, 10, 30, 0, TimeSpan.Zero);
    private static readonly DateTime _stored = new(2027, 3, 1, 12, 30, 15, 500, DateTimeKind.Utc);

    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly List<IDisposable> _disposables = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        _temp.Dispose();
    }

    private static HookId HurtId => EditorCorpus.PlayerHurt.Id;

    private static Func<Project, Project> Deprecate(string replacement, DateTime date) =>
        project => HookEdits.UpdateSimple(project, HurtId, hook => hook with { Deprecation = new Deprecation(replacement, date) });

    private async Task<(ProjectSession Session, EditorViewModel Shell, SimpleHookEditorViewModel Editor)> CreateAsync(Func<Project, Project>? prepare = null, Project? project = null)
    {
        // The deprecation is in the file the session opens, so that it has no undo step of its own.
        var session = await EditorCorpus.OpenAsync(_temp, prepare is null ? project : prepare(project ?? EditorCorpus.Project()), "project", Token);

        var shell = new EditorViewModel(session, _dialogs, new FakeFilePickerService(), new FakeWindowService(), new FakeGameAssemblyService(), new FakePatchRunner());
        _disposables.Add(shell);
        var editor = new SimpleHookEditorViewModel(HurtId, session, shell.ApplyEdit, _dialogs, new FakeClock(_now));
        _disposables.Add(editor);

        return (session, shell, editor);
    }

    private static Deprecation? DeprecationOf(ProjectSession session) => Hook(session).Deprecation;

    private static SimpleHook Hook(ProjectSession session) =>
        session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).OfType<SimpleHook>().Single(hook => hook.Id == HurtId);

    private static int UndoAll(ProjectSession session)
    {
        var steps = 0;
        while (session.Undo())
        {
            steps++;
        }

        return steps;
    }

    // ------------------------------------------------------------------------------------------------------------------------ the checkbox

    [Fact]
    public async Task Ticking_deprecated_applies_one_undoable_edit_with_an_empty_replacement_and_a_date_sixty_days_ahead()
    {
        var (session, _, editor) = await CreateAsync();
        Assert.False(editor.IsDeprecated);
        Assert.Null(DeprecationOf(session));
        var before = session.Project;

        editor.IsDeprecated = true;

        Assert.Equal(string.Empty, editor.ReplacementHook);
        Assert.Equal("2027-03-02", editor.RemovalDateText);
        Assert.True(editor.HasPendingEdits);
        Assert.Empty(editor.ValidationErrors);
        Assert.Same(before, session.Project);

        Assert.True(editor.Commit());

        var notice = DeprecationOf(session);
        Assert.NotNull(notice);
        Assert.Equal(string.Empty, notice.ReplacementHook);
        Assert.Equal(new DateTime(2027, 3, 2, 0, 0, 0, DateTimeKind.Utc), notice.RemovalDate);
        Assert.Equal(DateTimeKind.Utc, notice.RemovalDate.Kind);
        Assert.False(editor.HasPendingEdits);
        Assert.Equal(1, UndoAll(session));
        Assert.Same(before, session.Project);
        Assert.False(editor.IsDeprecated);
    }

    [Fact]
    public async Task Unticking_deprecated_removes_the_notice_and_an_undo_brings_it_back_with_its_fields()
    {
        var (session, _, editor) = await CreateAsync(Deprecate("OnOther", _stored));
        Assert.True(editor.IsDeprecated);
        Assert.Equal("OnOther", editor.ReplacementHook);
        Assert.Equal("2027-03-01", editor.RemovalDateText);
        Assert.False(editor.HasPendingEdits);

        editor.IsDeprecated = false;
        Assert.True(editor.HasPendingEdits);
        Assert.True(editor.Commit());

        Assert.Null(DeprecationOf(session));
        Assert.Equal(1, UndoAll(session));
        Assert.Equal(new Deprecation("OnOther", _stored), DeprecationOf(session));
        Assert.True(editor.IsDeprecated);
        Assert.Equal("OnOther", editor.ReplacementHook);
        Assert.Equal("2027-03-01", editor.RemovalDateText);
    }

    [Fact]
    public async Task Ticking_again_after_unticking_starts_from_the_defaults_again()
    {
        var (_, _, editor) = await CreateAsync(Deprecate("OnOther", _stored));

        editor.IsDeprecated = false;
        editor.IsDeprecated = true;

        Assert.Equal(string.Empty, editor.ReplacementHook);
        Assert.Equal("2027-03-02", editor.RemovalDateText);
    }

    [Fact]
    public async Task Unticking_before_the_tick_was_applied_leaves_nothing_pending()
    {
        var (session, _, editor) = await CreateAsync();

        editor.IsDeprecated = true;
        editor.ReplacementHook = "OnOther";
        editor.IsDeprecated = false;

        Assert.False(editor.HasPendingEdits);
        Assert.False(editor.Commit());
        Assert.False(session.CanUndo);
    }

    // ------------------------------------------------------------------------------------------------------------------------ the replacement hook

    [Fact]
    public async Task Editing_the_replacement_trims_it_applies_one_undo_step_and_keeps_the_stored_date_exactly()
    {
        var (session, _, editor) = await CreateAsync(Deprecate("OnOther", _stored));

        editor.ReplacementHook = "  OnNewHook \t";
        Assert.True(editor.HasPendingEdits);
        Assert.Empty(editor.ValidationErrors);
        Assert.True(editor.Commit());

        var notice = DeprecationOf(session)!;
        Assert.Equal("OnNewHook", notice.ReplacementHook);
        Assert.Equal(_stored.Ticks, notice.RemovalDate.Ticks);
        Assert.Equal(DateTimeKind.Utc, notice.RemovalDate.Kind);
        Assert.Equal(1, UndoAll(session));
        Assert.Equal(new Deprecation("OnOther", _stored), DeprecationOf(session));
        Assert.Equal("OnOther", editor.ReplacementHook);
    }

    [Fact]
    public async Task An_empty_replacement_is_accepted_because_the_engine_passes_it_on_and_the_editor_says_so()
    {
        var (session, _, editor) = await CreateAsync();

        Assert.Null(editor.ReplacementHint);
        editor.IsDeprecated = true;
        Assert.NotNull(editor.ReplacementHint);
        Assert.Empty(editor.ValidationErrors);
        Assert.True(editor.Commit());
        Assert.Equal(string.Empty, DeprecationOf(session)!.ReplacementHook);

        editor.ReplacementHook = "   ";
        Assert.NotNull(editor.ReplacementHint);
        Assert.Empty(editor.ValidationErrors);

        editor.ReplacementHook = "OnOther";
        Assert.Null(editor.ReplacementHint);

        editor.ReplacementHook = string.Empty;
        editor.IsDeprecated = false;
        Assert.Null(editor.ReplacementHint);
    }

    [Fact]
    public async Task A_stored_replacement_with_surrounding_spaces_is_not_a_pending_edit()
    {
        var (session, _, editor) = await CreateAsync(Deprecate("  OnOther ", _stored));
        var before = session.Project;

        Assert.Equal("  OnOther ", editor.ReplacementHook);
        Assert.False(editor.HasPendingEdits);
        Assert.False(editor.Commit());
        Assert.Same(before, session.Project);
    }

    // ------------------------------------------------------------------------------------------------------------------------ the removal date

    [Fact]
    public async Task Editing_the_date_keeps_the_time_of_day_and_the_kind_and_is_one_undo_step()
    {
        var (session, _, editor) = await CreateAsync(Deprecate("OnOther", _stored));

        editor.RemovalDateText = " 2027-04-02 ";
        Assert.Empty(editor.ValidationErrors);
        Assert.True(editor.Commit());

        var notice = DeprecationOf(session)!;
        Assert.Equal(new DateTime(2027, 4, 2, 12, 30, 15, 500, DateTimeKind.Utc), notice.RemovalDate);
        Assert.Equal(DateTimeKind.Utc, notice.RemovalDate.Kind);
        Assert.Equal("OnOther", notice.ReplacementHook);
        Assert.Equal(1, UndoAll(session));
        Assert.Equal(_stored, DeprecationOf(session)!.RemovalDate);
        Assert.Equal("2027-03-01", editor.RemovalDateText);
    }

    [Fact]
    public async Task Editing_the_date_of_a_value_of_an_unspecified_kind_keeps_that_kind()
    {
        var (session, _, editor) = await CreateAsync();
        session.Apply("Deprecate", Deprecate("OnOther", new DateTime(2027, 3, 1, 8, 0, 0, DateTimeKind.Unspecified)));

        editor.RemovalDateText = "2028-01-31";
        Assert.True(editor.Commit());

        var date = DeprecationOf(session)!.RemovalDate;
        Assert.Equal(new DateTime(2028, 1, 31, 8, 0, 0), date);
        Assert.Equal(DateTimeKind.Unspecified, date.Kind);
    }

    [Fact]
    public async Task The_replacement_and_the_date_are_applied_together_as_one_edit()
    {
        var (session, _, editor) = await CreateAsync();

        editor.IsDeprecated = true;
        editor.ReplacementHook = "OnPlayerHurtV2";
        editor.RemovalDateText = "2027-06-15";
        Assert.True(editor.Commit());

        Assert.Equal(new Deprecation("OnPlayerHurtV2", new DateTime(2027, 6, 15, 0, 0, 0, DateTimeKind.Utc)), DeprecationOf(session));
        Assert.Equal(1, UndoAll(session));
    }

    [Theory]
    [InlineData("banana")]
    [InlineData("2027-13-01")]
    [InlineData("2027-02-30")]
    [InlineData("01/02/2027")]
    [InlineData("2027-1-5")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_date_that_is_not_yyyy_MM_dd_shows_an_error_and_never_reaches_the_project(string text)
    {
        var (session, _, editor) = await CreateAsync(Deprecate("OnOther", _stored));
        var before = session.Project;

        editor.RemovalDateText = text;

        var error = Assert.Single(editor.ValidationErrors);
        Assert.Contains("yyyy-MM-dd", error, StringComparison.Ordinal);
        Assert.StartsWith("Removal date", error, StringComparison.Ordinal);

        // The same sentence is the one that is shown under the date.
        Assert.True(editor.HasRemovalDateError);
        Assert.Equal(error, editor.RemovalDateError);
        Assert.True(editor.HasErrors);
        Assert.False(editor.Commit());
        Assert.Same(before, session.Project);
        Assert.False(session.CanUndo);
        Assert.Equal(text, editor.RemovalDateText);

        editor.RemovalDateText = "2027-05-05";
        Assert.Empty(editor.ValidationErrors);
        Assert.True(editor.Commit());
        Assert.Equal(new DateTime(2027, 5, 5, 12, 30, 15, 500), DeprecationOf(session)!.RemovalDate);
    }

    [Fact]
    public async Task An_invalid_date_does_not_matter_while_the_hook_is_not_deprecated()
    {
        var (session, _, editor) = await CreateAsync();

        editor.RemovalDateText = "banana";

        Assert.Empty(editor.ValidationErrors);
        Assert.False(editor.HasPendingEdits);
        Assert.False(editor.Commit());
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task A_read_only_editor_ignores_the_deprecation_fields()
    {
        var project = EditorCorpus.Project();
        project = project with { Layers = project.Layers.SetItem(0, project.Layers[0] with { ReadOnly = true }) };
        var (session, _, editor) = await CreateAsync(project: project);

        editor.IsDeprecated = true;
        editor.ReplacementHook = "x";
        editor.RemovalDateText = "2030-01-01";

        Assert.False(editor.IsDeprecated);
        Assert.Equal(string.Empty, editor.ReplacementHook);
        Assert.False(editor.HasPendingEdits);
        Assert.False(editor.Commit());
        Assert.False(session.CanUndo);
    }

    // ------------------------------------------------------------------------------------------------------------------------ the conversion

    [Fact]
    public async Task Converting_a_deprecated_hook_says_that_the_notice_goes_too()
    {
        var (session, _, editor) = await CreateAsync(Deprecate("OnOther", _stored));

        await editor.ConvertCommand.ExecuteAsync(null);

        var confirmation = Assert.Single(_dialogs.Confirmations);
        Assert.NotEqual(_plainConversion, confirmation.Message);
        Assert.Contains("deprecation", confirmation.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("You can undo this.", confirmation.Message, StringComparison.Ordinal);
        Assert.Equal("Convert", confirmation.Accept);
        Assert.IsType<ModifyHook>(session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).Single(hook => hook.Id == HurtId));

        Assert.Equal(1, UndoAll(session));
        Assert.Equal(new Deprecation("OnOther", _stored), DeprecationOf(session));
    }

    [Fact]
    public async Task Converting_a_hook_that_is_not_deprecated_keeps_the_plain_question()
    {
        var (_, _, editor) = await CreateAsync();

        await editor.ConvertCommand.ExecuteAsync(null);

        Assert.Equal(_plainConversion, Assert.Single(_dialogs.Confirmations).Message);
    }

    [Fact]
    public async Task The_question_follows_the_tick_that_was_pending_when_the_conversion_started()
    {
        var (_, _, ticked) = await CreateAsync();
        ticked.IsDeprecated = true;
        await ticked.ConvertCommand.ExecuteAsync(null);
        Assert.Contains("deprecation", Assert.Single(_dialogs.Confirmations).Message, StringComparison.OrdinalIgnoreCase);

        _dialogs.Confirmations.Clear();
        var (_, _, unticked) = await CreateAsync(Deprecate("OnOther", _stored));
        unticked.IsDeprecated = false;
        await unticked.ConvertCommand.ExecuteAsync(null);
        Assert.Equal(_plainConversion, Assert.Single(_dialogs.Confirmations).Message);
    }

    // ------------------------------------------------------------------------------------------------------------------------ the hook list row

    [Fact]
    public async Task The_row_of_the_hook_list_follows_the_deprecation_through_edits_and_undo()
    {
        var (session, shell, editor) = await CreateAsync();
        var row = shell.HookList.Items.Single(item => item.Id == HurtId);
        var changes = new List<string?>();
        row.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.False(row.IsDeprecated);
        Assert.All(shell.HookList.Items, static item => Assert.False(item.IsDeprecated));

        editor.IsDeprecated = true;
        Assert.True(editor.Commit());
        Assert.True(row.IsDeprecated);
        Assert.Contains(nameof(HookListItemViewModel.IsDeprecated), changes);
        Assert.Same(row, shell.HookList.Items.Single(item => item.Id == HurtId));
        Assert.Equal(["OnPlayerHurt"], shell.HookList.Items.Where(static item => item.IsDeprecated).Select(static item => item.Name));

        Assert.True(session.Undo());
        Assert.False(row.IsDeprecated);
        Assert.True(session.Redo());
        Assert.True(row.IsDeprecated);

        editor.IsDeprecated = false;
        Assert.True(editor.Commit());
        Assert.False(row.IsDeprecated);
    }

    [Fact]
    public async Task A_hook_that_is_deprecated_when_the_list_is_made_is_marked_from_the_start()
    {
        var (_, shell, _) = await CreateAsync(Deprecate("OnOther", _stored));

        Assert.Equal(["OnPlayerHurt"], shell.HookList.Items.Where(static item => item.IsDeprecated).Select(static item => item.Name));
    }

    // ------------------------------------------------------------------------------------------------------------------------ the .opj export

    [Fact]
    public async Task A_deprecated_hook_survives_the_v1_export_with_its_replacement_and_its_exact_date()
    {
        var (session, _, editor) = await CreateAsync(Deprecate("OnOther", _stored));
        editor.ReplacementHook = "OnPlayerHurtV2";
        Assert.True(editor.Commit());

        var other = new DateTime(2027, 4, 2, 0, 0, 0, DateTimeKind.Utc);
        var path = _temp.Combine("export", "Rust.opj");
        Directory.CreateDirectory(_temp.Combine("export"));
        var diagnostics = await ProjectFile.ExportLegacyAsync(path, new LayerMerger().Merge(session.Project), Token);
        Assert.DoesNotContain(diagnostics, static diagnostic => diagnostic.Severity == Severity.Error);

        // The edited hook, and a second hook with a date at a time of day (the stored one), read back from the file.
        var reopened = await ProjectSession.OpenAsync(path, Token);
        var notice = reopened.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).OfType<SimpleHook>().Single(hook => hook.Name == "OnPlayerHurt").Deprecation;
        Assert.NotNull(notice);
        Assert.Equal("OnPlayerHurtV2", notice.ReplacementHook);
        Assert.Equal(_stored.Ticks, notice.RemovalDate.Ticks);

        // Editing the date to a date-only value writes that date, and nothing else of the notice changes.
        editor.RemovalDateText = "2027-04-02";
        Assert.True(editor.Commit());
        Assert.Equal(other.Date, DeprecationOf(session)!.RemovalDate.Date);
        Assert.Equal(_stored.TimeOfDay, DeprecationOf(session)!.RemovalDate.TimeOfDay);
        var path2 = _temp.Combine("export", "Rust2.opj");
        _ = await ProjectFile.ExportLegacyAsync(path2, new LayerMerger().Merge(session.Project), Token);
        var again = await ProjectSession.OpenAsync(path2, Token);
        var notice2 = again.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).OfType<SimpleHook>().Single(hook => hook.Name == "OnPlayerHurt").Deprecation;
        Assert.Equal(DeprecationOf(session)!.RemovalDate.Ticks, notice2!.RemovalDate.Ticks);
        Assert.Equal("OnPlayerHurtV2", notice2.ReplacementHook);
    }
}
