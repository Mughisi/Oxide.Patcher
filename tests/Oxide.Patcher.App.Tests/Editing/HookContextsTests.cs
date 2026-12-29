using Oxide.Patcher.App.Editing.Exceptions;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editing;

public sealed class HookContextsTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static HookId Hurt => EditorCorpus.PlayerHurt.Id;

    private static HookId Init => EditorCorpus.PlayerInit.Id;

    private static HookId Spawned => EditorCorpus.EntitySpawned.Id;

    public void Dispose() => _temp.Dispose();

    private static string? ContextOf(Project project, HookId id) => HookEdits.Find(project, id)!.Value.Hook.ContextFingerprint;

    private static HookContexts Recorded(Project project, HookId id, string fingerprint = "c1")
    {
        var contexts = new HookContexts();
        contexts.Record(project, [(id, fingerprint)]);

        return contexts;
    }

    private async Task<ProjectSession> OpenAsync(Project? project = null) => await EditorCorpus.OpenAsync(_temp, project, ct: Token);

    [Fact]
    public void A_recorded_context_is_applied_to_a_hook_that_has_none()
    {
        var project = EditorCorpus.Project();
        var contexts = Recorded(project, Hurt);

        var result = contexts.Apply(project);

        Assert.Equal("c1", ContextOf(result, Hurt));
        Assert.Null(ContextOf(result, Init));
        Assert.Same(result, contexts.Apply(result));
        Assert.Same(project, new HookContexts().Apply(project));
    }

    [Fact]
    public void It_is_not_applied_after_the_hook_moved()
    {
        var project = EditorCorpus.Project();
        var contexts = Recorded(project, Hurt);
        var hook = HookEdits.Find(project, Hurt)!.Value.Hook;

        Project[] moved =
        [
            EditorCorpus.SetIndex(Hurt, 7)(project),
            HookEdits.UpdateSimple(project, Hurt, static h => h with { IndexBase = IndexBase.Original }),
            HookEdits.ReplaceHook(project, Hurt, hook with { TypeName = "BaseNpc" }),
            HookEdits.ReplaceHook(project, Hurt, hook with { Signature = EditorCorpus.Init }),
            HookEdits.ReplaceHook(project, Hurt, hook with { AssemblyName = EditorCorpus.Other }),
        ];

        Assert.All(moved, one => Assert.Same(one, contexts.Apply(one)));

        // Back where it was recorded, the context fits again.
        Assert.Equal("c1", ContextOf(contexts.Apply(EditorCorpus.SetIndex(Hurt, 1)(moved[0])), Hurt));
    }

    [Fact]
    public void It_is_not_applied_after_the_number_of_covered_instructions_changed()
    {
        var project = EditorCorpus.Project();
        var contexts = Recorded(project, Init);

        var changed = HookEdits.UpdateModify(project, Init, static h => h with { RemoveCount = 3 });

        Assert.Same(changed, contexts.Apply(changed));
    }

    [Fact]
    public void It_is_not_applied_to_a_hook_of_another_build()
    {
        var project = EditorCorpus.Project();
        var contexts = Recorded(project, Hurt);

        var rehashed = HookEdits.UpdateSimple(project, Hurt, static h => h with { MsilHash = "other=" });

        Assert.Same(rehashed, contexts.Apply(rehashed));
    }

    [Fact]
    public void A_stored_context_is_not_replaced()
    {
        var project = HookEdits.UpdateSimple(EditorCorpus.Project(), Hurt, static h => h with { ContextFingerprint = "stored" });
        var contexts = Recorded(project, Hurt);

        Assert.Same(project, contexts.Apply(project));
    }

    [Fact]
    public void A_read_only_layer_is_left_alone()
    {
        var writable = EditorCorpus.Project();
        var project = writable with { Layers = writable.Layers.SetItem(0, writable.Layers[0] with { ReadOnly = true }) };
        var contexts = Recorded(project, Hurt);

        Assert.Same(project, contexts.Apply(project));
    }

    [Fact]
    public async Task Saving_writes_recorded_contexts_and_stays_clean_with_no_undo_step()
    {
        var session = await OpenAsync();
        session.Contexts.Record(session.Project, [(Hurt, "c1")]);

        await session.SaveAsync(Token);

        Assert.Equal("c1", ContextOf(session.Project, Hurt));
        Assert.False(session.IsDirty);
        Assert.False(session.CanUndo);
        Assert.False(session.CanRedo);
        Assert.True(session.IsSaved(Hurt));
        Assert.False(session.HasUnsavedChanges(0));
        Assert.Equal("c1", ContextOf(session.Resolved.Project, Hurt));

        var reopened = await ProjectSession.OpenAsync(session.FilePath!, Token);
        Assert.Equal("c1", ContextOf(reopened.Project, Hurt));
    }

    [Fact]
    public async Task Recording_does_not_mark_the_project_changed()
    {
        var session = await OpenAsync();
        var before = session.Project;
        var raised = 0;
        session.Changed += (_, _) => raised++;

        session.Contexts.Record(session.Project, [(Hurt, "c1")]);

        Assert.Same(before, session.Project);
        Assert.False(session.IsDirty);
        Assert.False(session.CanUndo);
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task Undo_and_redo_across_a_save_compare_with_what_was_saved()
    {
        var session = await OpenAsync();
        session.Apply("rename", EditorCorpus.Rename(Spawned, "OnOther"));
        session.Contexts.Record(session.Project, [(Hurt, "c1")]);
        await session.SaveAsync(Token);

        Assert.True(session.Undo());
        Assert.True(session.IsDirty);
        Assert.True(session.IsSaved(Hurt));
        Assert.Equal("c1", ContextOf(session.Project, Hurt));

        Assert.True(session.Redo());
        Assert.False(session.IsDirty);

        // The other way round: what was undone before the save is redone after it.
        Assert.True(session.Undo());
        await session.SaveAsync(Token);
        Assert.True(session.Redo());
        Assert.True(session.IsSaved(Hurt));
        Assert.True(session.Undo());
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task An_undo_does_not_give_a_hook_the_context_of_another_place()
    {
        var session = await OpenAsync();
        session.Apply("move", EditorCorpus.SetIndex(Hurt, 7));
        session.Contexts.Record(session.Project, [(Hurt, "at7")]);
        await session.SaveAsync(Token);

        session.Undo();
        Assert.Null(ContextOf(session.Project, Hurt));
        Assert.True(session.IsDirty);

        session.Redo();
        Assert.Equal("at7", ContextOf(session.Project, Hurt));
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task Undoing_an_edit_that_only_applied_the_contexts_stays_clean_after_the_save()
    {
        var session = await OpenAsync();
        session.Contexts.Record(session.Project, [(Hurt, "c1")]);
        session.Apply("record contexts", session.Contexts.Apply);
        await session.SaveAsync(Token);

        Assert.True(session.Undo());

        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task An_edit_made_while_the_save_runs_stays_unsaved_and_undoing_it_is_clean()
    {
        var session = await OpenAsync();
        session.Contexts.Record(session.Project, [(Hurt, "c1")]);
        session.AfterCoreSaveForTests = () => session.Apply("rename", EditorCorpus.Rename(Spawned, "OnOther"));

        await session.SaveAsync(Token);

        Assert.True(session.IsDirty);
        Assert.Equal("c1", ContextOf(session.Project, Hurt));
        Assert.True(session.Undo());
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task A_context_recorded_while_the_save_runs_waits_for_the_next_save()
    {
        var session = await OpenAsync();
        session.AfterCoreSaveForTests = () => session.Contexts.Record(session.Project, [(Hurt, "c1")]);

        await session.SaveAsync(Token);

        Assert.Null(ContextOf(session.Project, Hurt));
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task States_that_share_a_hook_share_it_with_its_context_after_the_save()
    {
        var session = await OpenAsync();

        // Another hook of the same layer: the two states have their own layers and one record of this hook.
        session.Apply("rename", EditorCorpus.Rename(Hurt, "OnOther"));
        session.Contexts.Record(session.Project, [(Init, "c1")]);
        await session.SaveAsync(Token);
        var saved = HookEdits.Find(session.Project, Init)!.Value.Hook;

        session.Undo();

        Assert.Same(saved, HookEdits.Find(session.Project, Init)!.Value.Hook);
    }

    [Fact]
    public async Task A_cancelled_save_leaves_the_project_as_it_was_and_the_context_waiting()
    {
        var session = await OpenAsync();
        session.Contexts.Record(session.Project, [(Hurt, "c1")]);
        var before = session.Project;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await session.SaveAsync(cancelled.Token));

        Assert.Same(before, session.Project);
        Assert.False(session.IsDirty);
        Assert.False(session.CanUndo);

        await session.SaveAsync(Token);
        Assert.Equal("c1", ContextOf(session.Project, Hurt));
    }

    [Fact]
    public async Task A_refused_Save_As_leaves_the_project_and_the_history_as_they_were()
    {
        var session = await OpenAsync();
        session.Apply("rename", EditorCorpus.Rename(Spawned, "OnOther"));
        session.Contexts.Record(session.Project, [(Hurt, "c1")]);
        var before = session.Project;
        var bare = (await EditorCorpus.OpenBareOpjAsync(_temp, ct: Token)).Session;
        bare.Contexts.Record(bare.Project, [(Hurt, "c1")]);
        var bareBefore = bare.Project;

        // A file this session did not load is where its layer would go.
        var target = _temp.Combine("taken");
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(target, bare.LayerFileNames[0]), "not ours", Token);

        await Assert.ThrowsAsync<LayerFileExistsException>(async () => await bare.SaveAsAsync(Path.Combine(target, "game.opproj"), cancellationToken: Token));

        Assert.Same(bareBefore, bare.Project);
        Assert.False(bare.IsDirty);
        Assert.Same(before, session.Project);
        Assert.True(session.Undo());
        Assert.Null(ContextOf(session.Project, Hurt));
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task Save_As_writes_recorded_contexts_and_stays_clean()
    {
        var session = await OpenAsync();
        session.Apply("rename", EditorCorpus.Rename(Spawned, "OnOther"));
        session.Contexts.Record(session.Project, [(Hurt, "c1")]);
        var path = _temp.Combine("elsewhere", "game.opproj");

        await session.SaveAsAsync(path, cancellationToken: Token);

        Assert.Equal("c1", ContextOf(session.Project, Hurt));
        Assert.False(session.IsDirty);
        var reopened = await ProjectSession.OpenAsync(path, Token);
        Assert.Equal("c1", ContextOf(reopened.Project, Hurt));
        Assert.True(session.Undo());
        Assert.Equal("c1", ContextOf(session.Project, Hurt));
        Assert.True(session.Redo());
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task Save_As_of_a_bare_opj_writes_recorded_contexts_into_the_new_layer_file()
    {
        var (session, original) = await EditorCorpus.OpenBareOpjAsync(_temp, ct: Token);
        var content = await File.ReadAllTextAsync(original, Token);
        session.Contexts.Record(session.Project, [(Hurt, "c1")]);
        var path = _temp.Combine("converted", "game.opproj");

        await session.SaveAsAsync(path, cancellationToken: Token);

        Assert.Equal("c1", ContextOf(session.Project, Hurt));
        Assert.False(session.IsDirty);
        Assert.False(session.HasUnsavedChanges(0));
        var reopened = await ProjectSession.OpenAsync(path, Token);
        Assert.Equal("c1", ContextOf(reopened.Project, Hurt));
        Assert.Equal(content, await File.ReadAllTextAsync(original, Token));
    }

    [Fact]
    public async Task A_layer_the_save_did_not_write_is_left_as_its_file_holds_it()
    {
        var session = await OpenAsync();
        var killed = EditorCorpus.PlayerKilled.Id;
        session.Contexts.Record(session.Project, [(killed, "c1")]);
        session.ApplyLayers("remove", static stack => stack.Remove(1));
        await session.SaveAsync(Token);

        Assert.True(session.Undo());

        Assert.Null(ContextOf(session.Project, killed));
        Assert.False(session.HasUnsavedChanges(1));
    }
}
