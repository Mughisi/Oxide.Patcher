using Oxide.Patcher.App.Editing.Exceptions;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Projects;
using Xunit;

namespace Oxide.Patcher.App.Editing;

public sealed class ProjectSessionLayersTests : IDisposable
{
    private static readonly MethodSignature _hurt = new(MethodExposure.Public, "System.Void", "Hurt", ["System.Single", "System.String"]);

    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private static SimpleHook Hook(string name, int index = 1) =>
        new(HookId.From("Assembly-CSharp.dll", "BasePlayer", _hurt, name), name, name, "A hook", "Player", "Assembly-CSharp.dll", "BasePlayer", _hurt, "hash=", false, null, null, 0, null)
        {
            InjectionIndex = index,
            ReturnBehavior = ReturnBehavior.ExitWhenValidType,
            ArgumentBehavior = ArgumentBehavior.All
        };

    private static Layer Layer(string name, params string[] hooks) =>
        new(name, LayerRole.Base, false, "build-1", hooks.Length == 0 ? [] : [new Manifest("Assembly-CSharp.dll", [.. hooks.Select(static hook => Hook(hook))], [], [])]);

    private static string[] HooksOf(Layer layer) => [.. layer.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static hook => hook.Name)];

    private static async Task<string[]> HooksInAsync(string file)
    {
        var result = await new OpjLayerStore(file).LoadAsync(Token);

        return HooksOf(Assert.IsType<Layer>(result.Layer));
    }

    private static async Task<ProjectDocument> ReloadAsync(string opproj) => await ProjectFile.LoadDocumentAsync(opproj, Token);

    // A project in its own folder whose layer files are where the paths say, relative to the project file.
    private async Task<string> WriteProjectAsync(string folder, params (Layer Layer, string Path)[] layers)
    {
        var path = _temp.Combine(folder, "game.opproj");
        Directory.CreateDirectory(_temp.Combine(folder));
        var project = new Project("Sample", @"C:\Game\Managed", null, [.. layers.Select(static entry => entry.Layer)]);
        await ProjectFile.SaveAsync(path, new ProjectDocument(project, [.. layers.Select(static entry => (string?)entry.Path)], [], []), Token);

        return path;
    }

    private Task<string> WriteThreeAsync(string folder) =>
        WriteProjectAsync(folder, (Layer("a", "A"), "a.opj"), (Layer("b", "B"), "sub/b.opj"), (Layer("c", "C"), "c.opj"));

    private async Task<string> WriteLayerFileAsync(string relative, Layer layer)
    {
        var path = _temp.Combine(relative);
        await new OpjLayerStore(path).SaveAsync(layer, Token);

        return path;
    }

    private async Task<string> WriteLegacyOpjAsync(string relative, params string[] hooks)
    {
        var path = _temp.Combine(relative);
        var project = new Project("Old", @"C:\Game\Managed", null, [Layer("old", hooks)]);
        await ProjectFile.ExportLegacyAsync(path, new LayerMerger().Merge(project), Token);

        return path;
    }

    // A layer file with a hook of an unknown kind in front of its good ones, which loading skips.
    private async Task<string> WritePartlyUnreadableAsync(string relative, string hook)
    {
        var path = await WriteLayerFileAsync(relative, Layer("partly", hook));
        var text = await File.ReadAllTextAsync(path, Token);
        var at = text.IndexOf("\"hooks\": [", StringComparison.Ordinal);
        Assert.True(at >= 0);
        await File.WriteAllTextAsync(path, text.Insert(at + "\"hooks\": [".Length, "{ \"type\": \"NoSuchKind\", \"name\": \"Lost\" },"), Token);

        return path;
    }

    private static async Task AddAsync(ProjectSession session, string file)
    {
        var check = await session.ReadLayerFileAsync(file, Token);
        Assert.Null(check.Problem);
        session.ApplyLayers("Add layer file", stack => stack.Add(check.Layer!, check.StoredPath));
    }

    private static void AddNew(ProjectSession session, string name, string path, params string[] hooks) =>
        session.ApplyLayers("New layer file", stack => stack.Add(Layer(name, hooks), path));

    [Fact]
    public async Task Moving_a_layer_moves_its_path_and_the_save_writes_each_layer_to_its_own_file()
    {
        var path = await WriteThreeAsync("p");
        var session = await ProjectSession.OpenAsync(path, Token);

        session.ApplyLayers("Move layer file", static stack => stack.Move(0, 2));

        Assert.Equal(["sub/b.opj", "c.opj", "a.opj"], session.Layers.Paths);
        Assert.Equal(["b", "c", "a"], session.Layers.Layers.Select(static layer => layer.Name));
        Assert.Equal(["b.opj", "c.opj", "a.opj"], session.LayerFileNames);
        Assert.True(session.IsDirty);

        // An edit after the move lands in the file of the layer that was edited.
        session.Apply("edit", static project => HookEdits.RemoveHook(project, Hook("B").Id));
        await session.SaveAsync(Token);

        Assert.False(session.IsDirty);
        Assert.Empty(await HooksInAsync(_temp.Combine("p", "sub", "b.opj")));
        Assert.Equal(["C"], await HooksInAsync(_temp.Combine("p", "c.opj")));
        Assert.Equal(["A"], await HooksInAsync(_temp.Combine("p", "a.opj")));
        var reloaded = await ReloadAsync(path);
        Assert.Equal(["sub/b.opj", "c.opj", "a.opj"], reloaded.LayerPaths);
        Assert.Equal(["b", "c", "a"], reloaded.Project!.Layers.Select(static layer => layer.Name));
    }

    [Fact]
    public async Task Undo_after_a_reorder_restores_both()
    {
        var session = await ProjectSession.OpenAsync(await WriteThreeAsync("p"), Token);
        var before = session.Layers;
        var changes = new List<SessionChangeKind>();
        session.Changed += (_, change) => changes.Add(change.Kind);

        session.ApplyLayers("Move layer file", static stack => stack.Move(2, 0));
        Assert.Equal(["c.opj", "a.opj", "sub/b.opj"], session.Layers.Paths);
        Assert.True(session.Undo());

        Assert.Equal(before, session.Layers);
        Assert.False(session.IsDirty);
        Assert.True(session.Redo());
        Assert.Equal(["c.opj", "a.opj", "sub/b.opj"], session.Layers.Paths);
        Assert.Equal(["c", "a", "b"], session.Project.Layers.Select(static layer => layer.Name));
        Assert.True(session.IsDirty);
        Assert.Equal([SessionChangeKind.Edit, SessionChangeKind.Undo, SessionChangeKind.Redo], changes);
    }

    [Fact]
    public async Task Swapping_two_layers_that_hold_the_same_is_a_change_and_no_move_is_not()
    {
        var session = await ProjectSession.OpenAsync(await WriteProjectAsync("p", (Layer("same", "A"), "one.opj"), (Layer("same", "A"), "two.opj")), Token);

        Assert.Throws<InvalidOperationException>(() => session.ApplyLayers("Move layer file", static stack => stack.Move(1, 1)));
        Assert.False(session.CanUndo);

        session.ApplyLayers("Move layer file", static stack => stack.Move(1, 0));
        Assert.True(session.IsDirty);
        Assert.Equal(["two.opj", "one.opj"], session.Layers.Paths);
    }

    [Fact]
    public async Task A_reorder_leaves_the_hooks_saved()
    {
        var session = await ProjectSession.OpenAsync(await WriteThreeAsync("p"), Token);

        session.ApplyLayers("Move layer file", static stack => stack.Move(0, 2));

        Assert.True(session.IsSaved(Hook("A").Id));
        Assert.True(session.IsSaved(Hook("B").Id));
    }

    [Fact]
    public async Task A_new_layer_file_is_created_by_the_save_not_before()
    {
        var path = await WriteThreeAsync("p");
        var session = await ProjectSession.OpenAsync(path, Token);
        var file = _temp.Combine("p", "new", "team.opj");

        var check = await session.ReadLayerFileAsync(file, Token);
        Assert.Null(check.Layer);
        Assert.Null(check.Problem);
        Assert.Equal("new/team.opj", check.StoredPath);
        AddNew(session, "team", check.StoredPath!, "T");

        Assert.False(File.Exists(file));
        Assert.Equal("team.opj", session.LayerFileNames[^1]);
        await session.SaveAsync(Token);

        Assert.Equal(["T"], await HooksInAsync(file));
        Assert.Equal(["a.opj", "sub/b.opj", "c.opj", "new/team.opj"], (await ReloadAsync(path)).LayerPaths);

        // The file is the project's own now: an edit and a second save do not ask about it.
        session.Apply("edit", static project => HookEdits.RemoveHook(project, Hook("T").Id));
        await session.SaveAsync(Token);
        Assert.Empty(await HooksInAsync(file));
    }

    [Fact]
    public async Task A_file_that_appeared_at_the_new_path_is_not_overwritten_without_asking()
    {
        var path = await WriteThreeAsync("p");
        var session = await ProjectSession.OpenAsync(path, Token);
        AddNew(session, "team", "team.opj", "Mine");
        var file = await WriteLayerFileAsync(Path.Combine("p", "team.opj"), Layer("theirs", "Theirs"));
        var projectBytes = await File.ReadAllBytesAsync(path, Token);

        var ex = await Assert.ThrowsAsync<LayerFileExistsException>(async () => await session.SaveAsync(Token));

        Assert.Equal([file], ex.ExistingPaths);
        Assert.Equal(["Theirs"], await HooksInAsync(file));
        Assert.Equal(projectBytes, await File.ReadAllBytesAsync(path, Token));
        Assert.True(session.IsDirty);

        await session.SaveAsAsync(path, overwriteExistingLayerFiles: true, Token);
        Assert.Equal(["Mine"], await HooksInAsync(file));
        Assert.True(File.Exists(file + ".bak"));
    }

    [Fact]
    public async Task A_new_layer_at_the_path_of_a_removed_file_is_not_written_over_it_without_asking()
    {
        var session = await ProjectSession.OpenAsync(await WriteThreeAsync("p"), Token);
        session.ApplyLayers("Remove layer file", static stack => stack.Remove(0));

        AddNew(session, "a", "a.opj");

        await Assert.ThrowsAsync<LayerFileExistsException>(async () => await session.SaveAsync(Token));
        Assert.Equal(["A"], await HooksInAsync(_temp.Combine("p", "a.opj")));
    }

    [Fact]
    public async Task Removing_a_layer_takes_it_out_of_the_project_and_leaves_its_file()
    {
        var path = await WriteThreeAsync("p");
        var file = _temp.Combine("p", "sub", "b.opj");
        var bytes = await File.ReadAllBytesAsync(file, Token);
        var session = await ProjectSession.OpenAsync(path, Token);

        session.ApplyLayers("Remove layer file", static stack => stack.Remove(1));
        Assert.Equal(["a.opj", "c.opj"], session.Layers.Paths);
        await session.SaveAsync(Token);

        Assert.Equal(bytes, await File.ReadAllBytesAsync(file, Token));
        Assert.False(File.Exists(file + ".bak"));
        Assert.Equal(["a.opj", "c.opj"], (await ReloadAsync(path)).LayerPaths);

        // One edit: undone, the layer is back where it was and the next save lists it again.
        Assert.True(session.Undo());
        Assert.Equal(["a.opj", "sub/b.opj", "c.opj"], session.Layers.Paths);
        await session.SaveAsync(Token);
        Assert.Equal(["a.opj", "sub/b.opj", "c.opj"], (await ReloadAsync(path)).LayerPaths);
        Assert.Equal(["B"], await HooksInAsync(file));
    }

    [Fact]
    public async Task The_last_layer_cannot_be_removed()
    {
        var session = await ProjectSession.OpenAsync(await WriteProjectAsync("p", (Layer("a", "A"), "a.opj")), Token);

        var ex = Assert.Throws<InvalidOperationException>(() => session.ApplyLayers("Remove layer file", static stack => stack.Remove(0)));
        Assert.Equal("The last layer file cannot be removed.", ex.Message);
        Assert.Throws<InvalidOperationException>(() => session.ApplyLayers("Remove layer file", static _ => new LayerStack([], [])));
        Assert.False(session.CanUndo);
        Assert.Single(session.Project.Layers);
    }

    [Fact]
    public async Task A_stack_that_cannot_be_written_is_refused()
    {
        var session = await ProjectSession.OpenAsync(await WriteThreeAsync("p"), Token);

        var listed = OperatingSystem.IsWindows() ? "SUB/B.opj" : "sub/b.opj";
        foreach (var path in new[] { "team.txt", @"\\server\share\team.opj", "a.opj", listed })
        {
            Assert.Throws<InvalidOperationException>(() => AddNew(session, "team", path));
        }

        Assert.Throws<InvalidOperationException>(() => session.ApplyLayers("bad", static stack => stack with { Paths = stack.Paths.RemoveAt(0) }));
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task An_edit_of_the_project_cannot_move_or_drop_a_layer()
    {
        var session = await ProjectSession.OpenAsync(await WriteThreeAsync("p"), Token);

        Assert.Throws<InvalidOperationException>(() => session.Apply("x", static project => project with { Layers = project.Layers.RemoveAt(0) }));
        Assert.Throws<InvalidOperationException>(() => session.Apply("x", static project => project with { Layers = [project.Layers[1], project.Layers[0], project.Layers[2]] }));
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task Adding_a_file_that_is_in_the_list_already_is_refused()
    {
        var session = await ProjectSession.OpenAsync(await WriteThreeAsync("p"), Token);

        // Where casing does not tell two files apart, another casing is the same file.
        var file = OperatingSystem.IsWindows() ? "B.opj" : "b.opj";
        var check = await session.ReadLayerFileAsync(_temp.Combine("p", "sub", file), Token);

        Assert.Null(check.Layer);
        Assert.Null(check.StoredPath);
        Assert.Equal($"{file} is in the list already.", check.Problem);

        // Also one that was added and is not saved yet.
        var team = await WriteLayerFileAsync(Path.Combine("p", "team.opj"), Layer("team", "T"));
        await AddAsync(session, team);
        Assert.Equal("team.opj is in the list already.", (await session.ReadLayerFileAsync(team, Token)).Problem);
    }

    [Fact]
    public async Task An_added_file_is_stored_relative_and_saved_without_a_question()
    {
        var path = await WriteThreeAsync("p");
        var shared = await WriteLayerFileAsync(Path.Combine("shared", "team.opj"), Layer("team", "T"));
        var session = await ProjectSession.OpenAsync(path, Token);

        var check = await session.ReadLayerFileAsync(shared, Token);
        Assert.False(check.IsOldFormat);
        Assert.Equal("../shared/team.opj", check.StoredPath);
        await AddAsync(session, shared);

        // The project that is open does not use it yet, so a save elsewhere does not say that it rewrites it.
        Assert.Equal(["a.opj", "b.opj", "c.opj"], session.LayerFilesRewrittenBySaveAs(_temp.Combine("other", "game.opproj")).Select(Path.GetFileName));
        await session.SaveAsync(Token);

        Assert.Equal("../shared/team.opj", (await ReloadAsync(path)).LayerPaths[^1]);
        Assert.Equal(["T"], await HooksInAsync(shared));
        Assert.Equal(4, session.LayerFilesRewrittenBySaveAs(_temp.Combine("other", "game.opproj")).Count);
    }

    [Fact]
    public async Task Adding_an_old_format_file_says_so()
    {
        var path = await WriteThreeAsync("p");
        var old = await WriteLegacyOpjAsync(Path.Combine("p", "old.opj"), "Old");
        var original = await File.ReadAllBytesAsync(old, Token);
        var session = await ProjectSession.OpenAsync(path, Token);

        var check = await session.ReadLayerFileAsync(old, Token);

        Assert.True(check.IsOldFormat);
        Assert.Null(check.Problem);
        Assert.Equal("old.opj", check.StoredPath);
        await AddAsync(session, old);
        Assert.Equal(original, await File.ReadAllBytesAsync(old, Token));

        await session.SaveAsync(Token);
        Assert.Equal(original, await File.ReadAllBytesAsync(old + ".bak", Token));
        Assert.False((await new OpjLayerStore(old).LoadAsync(Token)).IsLegacyFormat);
        Assert.Equal(["Old"], await HooksInAsync(old));
    }

    [Fact]
    public async Task A_damaged_file_gives_its_problem()
    {
        var session = await ProjectSession.OpenAsync(await WriteThreeAsync("p"), Token);
        var file = _temp.Combine("p", "broken.opj");
        await File.WriteAllTextAsync(file, "{ \"schema\": 2, ", Token);

        var check = await session.ReadLayerFileAsync(file, Token);

        Assert.Null(check.Layer);
        Assert.Null(check.StoredPath);
        Assert.StartsWith("broken.opj could not be read: ", check.Problem);

        var other = _temp.Combine("p", "notes.txt");
        await File.WriteAllTextAsync(other, "x", Token);
        Assert.Equal("notes.txt is not a layer file: a layer file ends in .opj.", (await session.ReadLayerFileAsync(other, Token)).Problem);
    }

    [Theory]
    [InlineData(@"\\server\share\team.opj")]
    [InlineData("//server/share/team.opj")]
    [InlineData(@"\\?\C:\team.opj")]
    public async Task A_network_path_is_refused(string path)
    {
        var session = await ProjectSession.OpenAsync(await WriteThreeAsync("p"), Token);

        var check = await session.ReadLayerFileAsync(path, Token);

        Assert.Null(check.Layer);
        Assert.Null(check.StoredPath);
        Assert.Contains("is a network or device path", check.Problem);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_an_unreadable_layer_entry_the_list_is_locked(bool missing)
    {
        var path = await WriteProjectAsync("p", (Layer("a", "A"), "a.opj"), (Layer("team", "T"), "team.opj"), (Layer("c", "C"), "c.opj"));
        var team = _temp.Combine("p", "team.opj");
        if (missing)
        {
            File.Delete(team);
        }
        else
        {
            await File.WriteAllTextAsync(team, "not a layer", Token);
        }

        var session = await ProjectSession.OpenAsync(path, Token);
        const string reason = "team.opj could not be read. Fix the file and open the project again to change the order.";

        Assert.Equal(reason, session.LayersLockedReason);
        Assert.Equal(reason, Assert.Throws<InvalidOperationException>(() => session.ApplyLayers("Move layer file", static stack => stack.Move(0, 1))).Message);
        Assert.Equal(reason, (await session.ReadLayerFileAsync(_temp.Combine("p", "d.opj"), Token)).Problem);
        Assert.False(session.CanUndo);

        session.Apply("edit", static project => HookEdits.RemoveHook(project, Hook("A").Id));
        await session.SaveAsync(Token);
        session.Apply("edit", static project => HookEdits.RemoveHook(project, Hook("C").Id));
        await session.SaveAsAsync(_temp.Combine("elsewhere", "game.opproj"), cancellationToken: Token);
        await session.SaveAsync(Token);

        // The entry is where it was, and still points at the same file; the file itself is as it was.
        var saved = await ReloadAsync(_temp.Combine("elsewhere", "game.opproj"));
        Assert.Equal("../p/team.opj", Assert.Single(saved.UnresolvedEntries).Path);
        Assert.Equal(1, saved.UnresolvedEntries[0].Index);
        Assert.Equal(["../p/a.opj", "../p/c.opj"], saved.LayerPaths);
        Assert.Equal(missing, !File.Exists(team));
    }

    [Fact]
    public async Task A_bare_opj_must_be_saved_as_a_project_first()
    {
        var opj = await WriteLegacyOpjAsync(Path.Combine("bare", "Rust.opj"), "A");
        var original = await File.ReadAllBytesAsync(opj, Token);
        var session = await ProjectSession.OpenAsync(opj, Token);
        var team = await WriteLayerFileAsync(Path.Combine("bare", "team.opj"), Layer("team", "T"));
        const string reason = "Save the project first, then add layer files.";

        Assert.Equal(reason, session.LayersLockedReason);
        Assert.Equal(reason, (await session.ReadLayerFileAsync(team, Token)).Problem);
        Assert.Equal(reason, Assert.Throws<InvalidOperationException>(() => AddNew(session, "new", "new.opj")).Message);

        await session.SaveAsAsync(_temp.Combine("saved", "game.opproj"), cancellationToken: Token);

        Assert.Null(session.LayersLockedReason);
        await AddAsync(session, team);
        await session.SaveAsync(Token);
        Assert.Equal(["Rust.opj", "../bare/team.opj"], (await ReloadAsync(session.FilePath!)).LayerPaths);

        // The legacy file that was opened is not taken in: a save would write the new format into it.
        Assert.Equal("Rust.opj is the legacy .opj this project was opened from; it is not used as a layer file.", (await session.ReadLayerFileAsync(opj, Token)).Problem);
        Assert.Throws<InvalidOperationException>(() => AddNew(session, "rust", "../bare/Rust.opj"));
        Assert.Equal(original, await File.ReadAllBytesAsync(opj, Token));
    }

    [Fact]
    public async Task Save_as_into_another_folder_after_a_reorder_keeps_every_path_right()
    {
        var session = await ProjectSession.OpenAsync(await WriteThreeAsync("p"), Token);
        session.ApplyLayers("Move layer file", static stack => stack.Move(0, 2));
        AddNew(session, "team", "team.opj", "T");
        var target = _temp.Combine("q", "r", "game.opproj");

        await session.SaveAsAsync(target, cancellationToken: Token);

        Assert.Equal(["../../p/sub/b.opj", "../../p/c.opj", "../../p/a.opj", "../../p/team.opj"], session.Layers.Paths);
        Assert.Equal(session.Layers.Paths, (await ReloadAsync(target)).LayerPaths);
        Assert.False(session.IsDirty);
        Assert.Equal(["B"], await HooksInAsync(_temp.Combine("p", "sub", "b.opj")));
        Assert.Equal(["C"], await HooksInAsync(_temp.Combine("p", "c.opj")));
        Assert.Equal(["A"], await HooksInAsync(_temp.Combine("p", "a.opj")));
        Assert.Equal(["T"], await HooksInAsync(_temp.Combine("p", "team.opj")));
    }

    [Fact]
    public async Task Undo_after_a_save_as_into_another_folder_still_names_the_same_files()
    {
        var session = await ProjectSession.OpenAsync(await WriteThreeAsync("p"), Token);
        session.ApplyLayers("Move layer file", static stack => stack.Move(0, 2));
        session.ApplyLayers("Remove layer file", static stack => stack.Remove(0));
        var target = _temp.Combine("q", "game.opproj");
        await session.SaveAsAsync(target, cancellationToken: Token);

        Assert.True(session.Undo());
        Assert.Equal(["../p/sub/b.opj", "../p/c.opj", "../p/a.opj"], session.Layers.Paths);
        Assert.True(session.Undo());
        Assert.Equal(["../p/a.opj", "../p/sub/b.opj", "../p/c.opj"], session.Layers.Paths);
        await session.SaveAsync(Token);

        Assert.Equal(["A"], await HooksInAsync(_temp.Combine("p", "a.opj")));
        Assert.Equal(["B"], await HooksInAsync(_temp.Combine("p", "sub", "b.opj")));
        Assert.Equal(["C"], await HooksInAsync(_temp.Combine("p", "c.opj")));
        Assert.Equal(["../p/a.opj", "../p/sub/b.opj", "../p/c.opj"], (await ReloadAsync(target)).LayerPaths);
        Assert.False(Directory.Exists(_temp.Combine("q", "sub")));
    }

    [Fact]
    public async Task What_an_added_file_would_lose_is_listed_until_it_is_written()
    {
        var path = await WriteThreeAsync("p");
        var file = await WritePartlyUnreadableAsync(Path.Combine("p", "partly.opj"), "Good");
        var session = await ProjectSession.OpenAsync(path, Token);

        var check = await session.ReadLayerFileAsync(file, Token);
        Assert.NotNull(check.Layer);
        Assert.Single(check.Skipped);
        Assert.Empty(session.LostBySaving);
        session.ApplyLayers("Add layer file", stack => stack.Add(check.Layer, check.StoredPath));

        Assert.Equal(file, Assert.Single(session.LostBySaving).Source);
        Assert.Equal(file, Assert.Single(session.MissingFromProject).Source);
        session.Undo();
        Assert.Empty(session.LostBySaving);
        Assert.Empty(session.MissingFromProject);
        session.Redo();
        Assert.Single(session.LostBySaving);

        await session.SaveAsync(Token);
        Assert.Empty(session.LostBySaving);
    }

    [Fact]
    public async Task What_a_removed_file_would_lose_is_not_asked_about_while_it_is_out()
    {
        var path = await WriteProjectAsync("p", (Layer("a", "A"), "a.opj"), (Layer("partly", "Good"), "partly.opj"));
        var file = await WritePartlyUnreadableAsync(Path.Combine("p", "partly.opj"), "Good");
        var bytes = await File.ReadAllBytesAsync(file, Token);
        var session = await ProjectSession.OpenAsync(path, Token);
        Assert.Single(session.LostBySaving);

        session.ApplyLayers("Remove layer file", static stack => stack.Remove(1));
        Assert.Empty(session.LostBySaving);
        Assert.Empty(session.MissingFromProject);
        await session.SaveAsync(Token);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(file, Token));

        // It comes back with the file still as it was: a save would take the hook out of it.
        session.Undo();
        Assert.Single(session.LostBySaving);
        Assert.Single(session.MissingFromProject);
    }

    [Fact]
    public async Task What_a_bare_opj_holds_that_was_not_read_is_still_missing_after_it_is_saved_as_a_project()
    {
        var opj = await WritePartlyUnreadableAsync(Path.Combine("bare", "Rust.opj"), "Good");
        var session = await ProjectSession.OpenAsync(opj, Token);
        Assert.Single(session.LostBySaving);
        Assert.Single(session.MissingFromProject);

        await session.SaveAsAsync(_temp.Combine("saved", "game.opproj"), cancellationToken: Token);

        Assert.Empty(session.LostBySaving);
        Assert.Equal(opj, Assert.Single(session.MissingFromProject).Source);
    }

    [Fact]
    public async Task A_file_that_was_taken_out_and_added_again_is_still_one_the_project_uses()
    {
        var session = await ProjectSession.OpenAsync(await WriteProjectAsync("p", (Layer("a", "A"), "a.opj"), (Layer("b", "B"), @"sub\b.opj")), Token);
        session.ApplyLayers("Remove layer file", static stack => stack.Remove(1));
        await AddAsync(session, _temp.Combine("p", "sub", "b.opj"));

        Assert.Equal(["a.opj", "b.opj"], session.LayerFilesRewrittenBySaveAs(_temp.Combine("other", "game.opproj")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_file_that_was_taken_out_is_still_not_exported_over()
    {
        var session = await ProjectSession.OpenAsync(await WriteThreeAsync("p"), Token);
        session.ApplyLayers("Remove layer file", static stack => stack.Remove(0));
        await session.SaveAsync(Token);
        var file = _temp.Combine("p", "a.opj");
        var bytes = await File.ReadAllBytesAsync(file, Token);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.ExportLegacyAsync(file, Token));

        Assert.Equal(bytes, await File.ReadAllBytesAsync(file, Token));
    }
}
