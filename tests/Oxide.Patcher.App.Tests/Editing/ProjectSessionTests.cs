using Oxide.Patcher.App.Editing.Exceptions;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Legacy;
using Oxide.Patcher.Serialization.Projects;
using Xunit;

namespace Oxide.Patcher.App.Editing;

public sealed class ProjectSessionTests : IDisposable
{
    private static readonly MethodSignature _hurt = new(MethodExposure.Public, "System.Void", "Hurt", ["System.Single", "System.String"]);

    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private static SimpleHook Hook(string name, int index) =>
        new(HookId.From("Assembly-CSharp.dll", "BasePlayer", _hurt, name), name, name, "A hook", "Player", "Assembly-CSharp.dll", "BasePlayer", _hurt, "hash=", false, null, null, 0, null)
        {
            InjectionIndex = index,
            ReturnBehavior = ReturnBehavior.ExitWhenValidType,
            ArgumentBehavior = ArgumentBehavior.All
        };

    private static Project Sample(string name = "Sample", string layerName = "main", string target = @"C:\Game\Managed") =>
        new(name, target, null, [Layer(layerName)]);

    private static Layer Layer(string name) =>
        new(name, LayerRole.Base, false, "build-1", [new Manifest("Assembly-CSharp.dll", [Hook("AHook", 1), Hook("BHook", 2)], [], [])]);

    private static Func<Project, Project> SetIndex(int index) => project =>
    {
        var layer = project.Layers[0];
        var manifest = layer.Manifests[0];
        var hook = Assert.IsType<SimpleHook>(manifest.Hooks[0]) with { InjectionIndex = index };

        return project with { Layers = project.Layers.SetItem(0, layer with { Manifests = layer.Manifests.SetItem(0, manifest with { Hooks = manifest.Hooks.SetItem(0, hook) }) }) };
    };

    private static int IndexOfFirstHook(Project project) => Assert.IsType<SimpleHook>(project.Layers[0].Manifests[0].Hooks[0]).InjectionIndex;

    private static int ResolvedIndex(ResolvedProject resolved) =>
        Assert.IsType<SimpleHook>(resolved.Manifests.Single().Hooks.Single(static h => h.Hook.Name == "AHook").Hook).InjectionIndex;

    private static int HookCount(Project project) => project.Layers.Sum(static l => l.Manifests.Sum(static m => m.Hooks.Length));

    private async Task<string> WriteOpprojAsync(string folder, Project? project = null)
    {
        var path = _temp.Combine(folder, "game.opproj");
        Directory.CreateDirectory(_temp.Combine(folder));
        await ProjectFile.SaveAsync(path, project ?? Sample(), Token);

        return path;
    }

    private async Task<string> WriteBareOpjAsync(string folder, string fileName = "Rust.opj", Project? project = null)
    {
        var path = _temp.Combine(folder, fileName);
        Directory.CreateDirectory(_temp.Combine(folder));
        await ProjectFile.ExportLegacyAsync(path, new LayerMerger().Merge(project ?? Sample()), Token);

        return path;
    }

    // Writes a project whose layer files are where the paths say, relative to the project file.
    private async Task<string> WriteWithLayerPathsAsync(string folder, params (Layer Layer, string Path)[] layers)
    {
        var path = _temp.Combine(folder, "game.opproj");
        Directory.CreateDirectory(_temp.Combine(folder));
        foreach (var (_, layerPath) in layers)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_temp.Combine(folder), layerPath))!);
        }

        var project = Sample() with { Layers = [.. layers.Select(static entry => entry.Layer)] };
        await ProjectFile.SaveAsync(path, new ProjectDocument(project, [.. layers.Select(static entry => (string?)entry.Path)], [], []), Token);

        return path;
    }

    [Fact]
    public async Task Layer_file_names_come_from_the_paths_and_tell_equal_names_apart()
    {
        // The file name, not the layer's name; a folder in front of the two that are called the same (also when only the case differs).
        var path = await WriteWithLayerPathsAsync(
            "names",
            (Layer("main"), "rust.opj"),
            (Layer("custom"), "a/custom.opj"),
            (Layer("custom"), "b/Custom.opj"),
            (Layer("other"), "x/same/team.opj"),
            (Layer("other"), "y/same/team.opj"));
        var session = await ProjectSession.OpenAsync(path, Token);

        Assert.Equal(["rust.opj", "a/custom.opj", "b/Custom.opj", "x/same/team.opj", "y/same/team.opj"], session.LayerFileNames);

        // A layer without a file has the name a save would give it, which keeps clear of the files the project has.
        session.Apply("add layers", static p => p with { Layers = p.Layers.Add(new Layer("new:one", LayerRole.Custom, false, null, [])).Add(new Layer("rust", LayerRole.Custom, false, null, [])) });
        Assert.Equal(["new_one.opj", "rust-2.opj"], session.LayerFileNames[^2..]);
        session.Undo();
        Assert.Equal(5, session.LayerFileNames.Length);

        var bare = await ProjectSession.OpenAsync(await WriteBareOpjAsync("bare"), Token);
        Assert.Equal(["Rust.opj"], bare.LayerFileNames);
        await bare.SaveAsAsync(_temp.Combine("saved", "game.opproj"), cancellationToken: Token);
        Assert.Equal(["Rust.opj"], bare.LayerFileNames);
        Assert.True(File.Exists(_temp.Combine("saved", "Rust.opj")));
    }

    [Fact]
    public async Task A_changed_hook_is_not_saved_until_the_save_and_after_an_undo_it_is()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        var a = Hook("AHook", 1).Id;
        var b = Hook("BHook", 2).Id;
        Assert.True(session.IsSaved(a));

        session.Apply("edit", SetIndex(7));
        Assert.False(session.IsSaved(a));
        Assert.True(session.IsSaved(b));

        await session.SaveAsync(Token);
        Assert.True(session.IsSaved(a));

        session.Apply("edit", SetIndex(9));
        Assert.False(session.IsSaved(a));
        session.Undo();
        Assert.True(session.IsSaved(a));

        // Gone or new is not saved either.
        session.Apply("remove", project => HookEdits.RemoveHook(project, a));
        Assert.False(session.IsSaved(a));
        Assert.True(session.IsSaved(b));
    }

    [Fact]
    public async Task A_hook_is_saved_only_when_every_layer_has_it_as_saved()
    {
        var project = Sample() with { Layers = [Layer("base"), Layer("custom")] };
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a", project), Token);
        var a = Hook("AHook", 1).Id;

        // The version underneath changes; the one that applies does not.
        session.Apply("edit the lower version", SetIndex(7));

        Assert.False(session.IsSaved(a));
        Assert.True(session.IsSaved(Hook("BHook", 2).Id));
    }

    [Fact]
    public async Task Opens_an_opproj_and_an_opj()
    {
        var opproj = await WriteOpprojAsync("a");
        var opj = await WriteBareOpjAsync("b");

        var fromProject = await ProjectSession.OpenAsync(opproj, Token);
        var fromLayer = await ProjectSession.OpenAsync(opj, Token);

        Assert.Equal(Path.GetFullPath(opproj), fromProject.FilePath);
        Assert.Equal("Sample", fromProject.DisplayName);
        Assert.False(fromProject.OpenedAsLayerOnly);
        Assert.False(fromProject.IsDirty);
        Assert.False(fromProject.CanUndo);
        Assert.False(fromProject.CanRedo);
        Assert.Equal(Sample().Layers[0], fromProject.Project.Layers.Single());

        Assert.Equal(Path.GetFullPath(opj), fromLayer.FilePath);
        Assert.True(fromLayer.OpenedAsLayerOnly);
        Assert.False(fromLayer.IsDirty);
        Assert.Single(fromLayer.Project.Layers);
        Assert.Equal(2, fromLayer.Resolved.Manifests.Single().Hooks.Length);
    }

    [Fact]
    public async Task Open_reports_load_diagnostics()
    {
        var opproj = await WriteOpprojAsync("a", Sample(target: @"Z:\NoSuch\Managed"));

        var session = await ProjectSession.OpenAsync(opproj, Token);

        Assert.Contains(session.LoadDiagnostics, static d => d.Code == DiagnosticCodes.TargetDirectoryMissing && d.Severity == Severity.Warning);
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task Open_of_a_missing_or_unreadable_file_throws_with_the_diagnostics()
    {
        var missing = await Assert.ThrowsAsync<ProjectOpenException>(async () => await ProjectSession.OpenAsync(_temp.Combine("nope.opproj"), Token));
        Assert.NotEmpty(missing.Diagnostics);

        var garbage = _temp.Combine("bad.opproj");
        await File.WriteAllTextAsync(garbage, "this is not json", Token);
        var bad = await Assert.ThrowsAsync<ProjectOpenException>(async () => await ProjectSession.OpenAsync(garbage, Token));
        Assert.Contains(bad.Diagnostics, static d => d.Severity == Severity.Error);
    }

    [Fact]
    public async Task Apply_marks_dirty_and_raises_Changed()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        var changes = new List<SessionChange>();
        var sender = (object?)null;
        session.Changed += (s, e) =>
        {
            sender = s;
            changes.Add(e);
        };

        session.Apply("Move injection point", SetIndex(7));

        Assert.True(session.IsDirty);
        Assert.True(session.CanUndo);
        Assert.False(session.CanRedo);
        Assert.Equal(7, IndexOfFirstHook(session.Project));
        Assert.Same(session, sender);
        Assert.Equal(new SessionChange("Move injection point", SessionChangeKind.Edit), Assert.Single(changes));
    }

    [Fact]
    public async Task Changed_is_raised_on_the_calling_thread_after_the_state_changed()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        int? raisedOn = null;
        var indexSeen = 0;
        session.Changed += (_, _) =>
        {
            raisedOn = Environment.CurrentManagedThreadId;
            indexSeen = IndexOfFirstHook(session.Project);
        };

        var callerThread = await Task.Run(() =>
        {
            session.Apply("edit", SetIndex(9));

            return Environment.CurrentManagedThreadId;
        }, Token);

        Assert.Equal(callerThread, raisedOn);
        Assert.Equal(9, indexSeen);
    }

    [Fact]
    public async Task Undo_restores_the_exact_previous_project_value()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        var before = session.Project;
        var changes = new List<SessionChange>();
        session.Apply("edit", SetIndex(7));
        session.Changed += (_, e) => changes.Add(e);

        var undone = session.Undo();

        Assert.True(undone);
        Assert.Equal(before, session.Project);
        Assert.Same(before, session.Project);
        Assert.False(session.CanUndo);
        Assert.True(session.CanRedo);
        Assert.Equal(new SessionChange("edit", SessionChangeKind.Undo), Assert.Single(changes));
    }

    [Fact]
    public async Task Undo_and_Redo_with_nothing_to_do_return_false_and_raise_nothing()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        var raised = 0;
        session.Changed += (_, _) => raised++;

        Assert.False(session.Undo());
        Assert.False(session.Redo());
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task Redo_reapplies()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        session.Apply("edit", SetIndex(7));
        var edited = session.Project;
        session.Undo();
        var changes = new List<SessionChange>();
        session.Changed += (_, e) => changes.Add(e);

        var redone = session.Redo();

        Assert.True(redone);
        Assert.Same(edited, session.Project);
        Assert.True(session.CanUndo);
        Assert.False(session.CanRedo);
        Assert.True(session.IsDirty);
        Assert.Equal(new SessionChange("edit", SessionChangeKind.Redo), Assert.Single(changes));
    }

    [Fact]
    public async Task A_new_edit_after_undo_clears_redo()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        session.Apply("first", SetIndex(7));
        session.Undo();
        Assert.True(session.CanRedo);

        session.Apply("second", SetIndex(8));

        Assert.False(session.CanRedo);
        Assert.False(session.Redo());
        Assert.Equal(8, IndexOfFirstHook(session.Project));
    }

    [Fact]
    public async Task Undo_to_the_saved_state_clears_dirty()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        session.Apply("one", SetIndex(7));
        session.Apply("two", SetIndex(8));
        Assert.True(session.IsDirty);

        session.Undo();
        Assert.True(session.IsDirty);
        session.Undo();
        Assert.False(session.IsDirty);

        session.Redo();
        Assert.True(session.IsDirty);
    }

    [Fact]
    public async Task Editing_back_to_an_equal_value_clears_dirty()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        var original = IndexOfFirstHook(session.Project);
        session.Apply("away", SetIndex(7));

        session.Apply("back", SetIndex(original));

        Assert.False(session.IsDirty);
        Assert.True(session.CanUndo);
    }

    [Fact]
    public async Task An_edit_that_does_not_change_the_project_throws_and_is_not_recorded()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        var original = IndexOfFirstHook(session.Project);
        var raised = 0;
        session.Changed += (_, _) => raised++;

        Assert.Throws<InvalidOperationException>(() => session.Apply("no-op", SetIndex(original)));

        Assert.Equal(0, raised);
        Assert.False(session.CanUndo);
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task A_no_op_edit_is_not_recorded()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        session.Apply("real", SetIndex(7));
        var raised = 0;
        session.Changed += (_, _) => raised++;

        // An edit that returns the same instance, or an equal copy of it, is refused and leaves no trace in the history.
        Assert.Throws<InvalidOperationException>(() => session.Apply("same instance", static p => p));
        Assert.Throws<InvalidOperationException>(() => session.Apply("equal copy", static p => p with { }));
        Assert.Throws<InvalidOperationException>(() => session.Apply("equal value", SetIndex(7)));

        Assert.Equal(0, raised);
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task Apply_rejects_null_arguments_and_a_null_result_and_keeps_the_state()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        var before = session.Project;

        Assert.Throws<ArgumentNullException>(() => session.Apply("x", null!));
        Assert.Throws<ArgumentNullException>(() => session.Apply(null!, SetIndex(3)));
        Assert.Throws<InvalidOperationException>(() => session.Apply("x", static _ => null!));
        Assert.Throws<NotSupportedException>(() => session.Apply("x", static _ => throw new NotSupportedException()));

        Assert.Same(before, session.Project);
        Assert.False(session.CanUndo);
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task Undo_depth_is_bounded_at_100_and_oldest_is_dropped()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        var originalIndex = IndexOfFirstHook(session.Project);
        for (var i = 1; i <= 105; i++)
        {
            session.Apply("edit " + i, SetIndex(1000 + i));
        }

        var undone = 0;
        while (session.Undo())
        {
            undone++;
        }

        Assert.Equal(100, undone);
        Assert.Equal(1005, IndexOfFirstHook(session.Project));
        Assert.NotEqual(originalIndex, IndexOfFirstHook(session.Project));
        Assert.True(session.IsDirty);
    }

    [Fact]
    public async Task Save_writes_the_project_and_clears_dirty()
    {
        var opproj = await WriteOpprojAsync("a");
        var session = await ProjectSession.OpenAsync(opproj, Token);
        session.Apply("edit", SetIndex(7));
        var changes = new List<SessionChange>();
        session.Changed += (_, e) => changes.Add(e);

        await session.SaveAsync(Token);

        Assert.False(session.IsDirty);
        Assert.True(session.CanUndo);
        Assert.Equal(SessionChangeKind.Saved, Assert.Single(changes).Kind);
        var reread = await ProjectFile.LoadDocumentAsync(opproj, Token);
        Assert.Equal(session.Project, reread.Project);
        Assert.Equal(7, IndexOfFirstHook(reread.Project!));

        session.Undo();
        Assert.True(session.IsDirty);
        session.Redo();
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task Save_writes_the_snapshot_taken_at_the_start_so_a_later_edit_stays_dirty()
    {
        var opproj = await WriteOpprojAsync("a");
        var session = await ProjectSession.OpenAsync(opproj, Token);
        session.Apply("edit", SetIndex(7));
        var save = session.SaveAsync(Token);
        session.Apply("later", SetIndex(8));
        await save;

        Assert.True(session.IsDirty);
        Assert.Equal(7, IndexOfFirstHook((await ProjectFile.LoadDocumentAsync(opproj, Token)).Project!));
    }

    [Fact]
    public async Task Save_on_a_bare_opj_is_refused()
    {
        var opj = await WriteBareOpjAsync("a");
        var bytes = await File.ReadAllBytesAsync(opj, Token);
        var snapshot = _temp.Snapshot();
        var session = await ProjectSession.OpenAsync(opj, Token);
        session.Apply("edit", SetIndex(7));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.SaveAsync(Token));

        Assert.Equal(bytes, await File.ReadAllBytesAsync(opj, Token));
        Assert.Equal(snapshot, _temp.Snapshot());
        Assert.True(session.IsDirty);
    }

    [Fact]
    public async Task SaveAs_writes_to_a_different_directory_and_never_touches_the_original_opj()
    {
        var opj = await WriteBareOpjAsync("original");
        var bytes = await File.ReadAllBytesAsync(opj, Token);
        var written = File.GetLastWriteTimeUtc(opj);
        var session = await ProjectSession.OpenAsync(opj, Token);
        session.Apply("edit", SetIndex(7));
        var target = _temp.Combine("saved", "Rust.opproj");
        var changes = new List<SessionChange>();
        session.Changed += (_, e) => changes.Add(e);

        await session.SaveAsAsync(target, cancellationToken: Token);

        Assert.Equal(bytes, await File.ReadAllBytesAsync(opj, Token));
        Assert.Equal(written, File.GetLastWriteTimeUtc(opj));
        Assert.Empty(Directory.GetFiles(_temp.Combine("original"), "*.bak"));
        Assert.Equal(Path.GetFullPath(target), session.FilePath);
        Assert.False(session.OpenedAsLayerOnly);
        Assert.False(session.IsDirty);
        Assert.Equal(SessionChangeKind.Saved, Assert.Single(changes).Kind);
        var reread = await ProjectFile.LoadDocumentAsync(target, Token);
        Assert.Equal(session.Project, reread.Project);
        Assert.Equal(7, IndexOfFirstHook(reread.Project!));

        // From now on Save goes to the new project and layer file, never to the original.
        session.Apply("again", SetIndex(9));
        await session.SaveAsync(Token);
        Assert.Equal(9, IndexOfFirstHook((await ProjectFile.LoadDocumentAsync(target, Token)).Project!));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(opj, Token));
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task SaveAs_refuses_the_original_opj_and_any_path_that_is_not_an_opproj()
    {
        var opj = await WriteBareOpjAsync("original");
        var bytes = await File.ReadAllBytesAsync(opj, Token);
        var session = await ProjectSession.OpenAsync(opj, Token);
        session.Apply("edit", SetIndex(7));

        await Assert.ThrowsAsync<ArgumentException>(async () => await session.SaveAsAsync(opj, cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentException>(async () => await session.SaveAsAsync(opj, overwriteExistingLayerFiles: true, Token));
        await Assert.ThrowsAsync<ArgumentException>(async () => await session.SaveAsAsync(_temp.Combine("other", "x.json"), cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentException>(async () => await session.SaveAsAsync("  ", cancellationToken: Token));

        Assert.Equal(bytes, await File.ReadAllBytesAsync(opj, Token));
        Assert.False(Directory.Exists(_temp.Combine("other")));
        Assert.True(session.IsDirty);
        Assert.True(session.OpenedAsLayerOnly);
    }

    [Fact]
    public async Task SaveAs_next_to_the_original_opj_never_overwrites_it_even_when_asked_to()
    {
        // The layer name is the file name of the opened .opj, so the layer would be written to the very file that was opened.
        var opj = await WriteBareOpjAsync("original", "main.opj");
        var bytes = await File.ReadAllBytesAsync(opj, Token);
        var session = await ProjectSession.OpenAsync(opj, Token);
        session.Apply("edit", SetIndex(7));
        var layerName = session.Project.Layers[0].Name;
        Assert.Equal("main", layerName);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.SaveAsAsync(_temp.Combine("original", "next.opproj"), cancellationToken: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.SaveAsAsync(_temp.Combine("original", "next.opproj"), overwriteExistingLayerFiles: true, Token));

        Assert.Equal(bytes, await File.ReadAllBytesAsync(opj, Token));
        Assert.False(File.Exists(_temp.Combine("original", "next.opproj")));
        Assert.True(session.OpenedAsLayerOnly);
    }

    [Fact]
    public async Task SaveAs_refuses_to_overwrite_a_layer_file_it_did_not_create_without_the_confirmation_flag()
    {
        var opj = await WriteBareOpjAsync("original", "Rust.opj");
        var session = await ProjectSession.OpenAsync(opj, Token);
        session.Apply("edit", SetIndex(7));
        var layerFile = _temp.Combine("target", "Rust.opj");
        Directory.CreateDirectory(_temp.Combine("target"));
        await File.WriteAllTextAsync(layerFile, "SOMEONE ELSE'S LAYER", Token);
        var project = _temp.Combine("target", "game.opproj");

        var refused = await Assert.ThrowsAsync<LayerFileExistsException>(async () => await session.SaveAsAsync(project, cancellationToken: Token));

        Assert.Equal([layerFile], refused.ExistingPaths);
        Assert.Equal("SOMEONE ELSE'S LAYER", await File.ReadAllTextAsync(layerFile, Token));
        Assert.False(File.Exists(project));
        Assert.False(File.Exists(layerFile + ".bak"));
        Assert.True(session.IsDirty);
        Assert.True(session.OpenedAsLayerOnly);

        await session.SaveAsAsync(project, overwriteExistingLayerFiles: true, Token);

        Assert.True(File.Exists(project));
        Assert.Equal("SOMEONE ELSE'S LAYER", await File.ReadAllTextAsync(layerFile + ".bak", Token));
        Assert.Equal(7, IndexOfFirstHook((await ProjectFile.LoadDocumentAsync(project, Token)).Project!));
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task The_layer_file_guard_predicts_the_file_names_Core_writes()
    {
        // The layer of a bare .opj is saved as <layer name>.opj: odd names are made safe the way Core does it (checked against what Core really wrote).
        foreach (var (layerName, expectedFile) in new[] { ("a:b", "a_b.opj"), ("CON", "_CON.opj"), ("x. ", "x.opj"), ("  ", "layer.opj"), ("Q", "Q.opj") })
        {
            var folder = "case-" + Guid.NewGuid().ToString("N");
            var opj = await WriteBareOpjAsync(folder + "-src", "src.opj");
            var session = await ProjectSession.OpenAsync(opj, Token);
            session.Apply("rename", p => p with { Layers = p.Layers.SetItem(0, p.Layers[0] with { Name = layerName }) });
            var target = _temp.Combine(folder, "t");
            Directory.CreateDirectory(target);
            var existing = Path.Combine(target, expectedFile);
            await File.WriteAllTextAsync(existing, "old", Token);

            var refused = await Assert.ThrowsAsync<LayerFileExistsException>(async () => await session.SaveAsAsync(Path.Combine(target, "p.opproj"), cancellationToken: Token));
            Assert.Equal([existing], refused.ExistingPaths);

            // Core writes into the same (previously empty) place under the predicted name.
            var clean = _temp.Combine(folder, "clean");
            await session.SaveAsAsync(Path.Combine(clean, "p.opproj"), cancellationToken: Token);
            Assert.Equal([expectedFile], Directory.GetFiles(clean, "*.opj").Select(Path.GetFileName).ToArray());
        }
    }

    [Fact]
    public async Task Layer_files_that_the_project_already_uses_are_not_conflicts()
    {
        var opproj = await WriteOpprojAsync("a");
        var session = await ProjectSession.OpenAsync(opproj, Token);
        session.Apply("edit", SetIndex(7));

        await session.SaveAsync(Token);
        await session.SaveAsAsync(_temp.Combine("a", "copy.opproj"), cancellationToken: Token);

        Assert.Equal(7, IndexOfFirstHook((await ProjectFile.LoadDocumentAsync(opproj, Token)).Project!));
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task ExportLegacy_writes_v1_and_keeps_bak()
    {
        var opproj = await WriteOpprojAsync("a");
        var session = await ProjectSession.OpenAsync(opproj, Token);
        var target = _temp.Combine("export", "Rust.opj");
        Assert.False(session.ExportTargetExists(target));

        var first = await session.ExportLegacyAsync(target, Token);

        Assert.Empty(first);
        Assert.True(session.ExportTargetExists(target));
        var v1 = await File.ReadAllBytesAsync(target, Token);
        var (readBack, problems) = LegacyOpjReader.Read(v1);
        Assert.Empty(problems);
        Assert.Equal(2, readBack!.Layers.Single().Manifests.Single().Hooks.Length);
        Assert.False(session.IsDirty);
        Assert.False(session.CanUndo);

        session.Apply("edit", SetIndex(7));
        var second = await session.ExportLegacyAsync(target, Token);

        Assert.Empty(second);
        Assert.Equal(v1, await File.ReadAllBytesAsync(target + ".bak", Token));
        Assert.NotEqual(v1, await File.ReadAllBytesAsync(target, Token));
        Assert.True(session.IsDirty);
        Assert.Equal(Sample(), (await ProjectFile.LoadDocumentAsync(opproj, Token)).Project);
    }

    [Fact]
    public async Task ExportLegacy_of_a_bare_opj_can_replace_it_and_keeps_the_original_as_bak()
    {
        var opj = await WriteBareOpjAsync("a");
        var original = await File.ReadAllBytesAsync(opj, Token);
        var session = await ProjectSession.OpenAsync(opj, Token);
        session.Apply("edit", SetIndex(7));

        Assert.True(session.ExportTargetExists(opj));
        await session.ExportLegacyAsync(opj, Token);

        Assert.Equal(original, await File.ReadAllBytesAsync(opj + ".bak", Token));
        Assert.NotEqual(original, await File.ReadAllBytesAsync(opj, Token));
    }

    [Fact]
    public async Task ExportLegacy_refuses_to_replace_a_layer_file_that_Save_As_wrote()
    {
        var opj = await WriteBareOpjAsync("original");
        var session = await ProjectSession.OpenAsync(opj, Token);
        session.Apply("edit", SetIndex(7));
        await session.SaveAsAsync(_temp.Combine("saved", "game.opproj"), cancellationToken: Token);
        var layerFile = _temp.Combine("saved", "Rust.opj");
        var bytes = await File.ReadAllBytesAsync(layerFile, Token);
        var snapshot = _temp.Snapshot();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.ExportLegacyAsync(layerFile, Token));

        // Other spellings of the same file are the same file on every OS; a different letter case is only the same file where the file system ignores case.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.ExportLegacyAsync(_temp.Combine("saved", "..", "saved", "Rust.opj"), Token));
        if (OperatingSystem.IsWindows())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.ExportLegacyAsync(_temp.Combine("saved", "RUST.opj"), Token));
        }


        Assert.Contains(layerFile, refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(layerFile, Token));
        Assert.Equal(snapshot, _temp.Snapshot());
    }

    [Fact]
    public async Task ExportLegacy_refuses_to_replace_a_layer_file_the_project_loaded()
    {
        var opproj = await WriteOpprojAsync("a");
        var layerFile = _temp.Combine("a", "main.opj");
        var bytes = await File.ReadAllBytesAsync(layerFile, Token);
        var session = await ProjectSession.OpenAsync(opproj, Token);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.ExportLegacyAsync(layerFile, Token));

        Assert.Equal(bytes, await File.ReadAllBytesAsync(layerFile, Token));
        Assert.False(File.Exists(layerFile + ".bak"));
        await session.ExportLegacyAsync(_temp.Combine("a", "other.opj"), Token);
        Assert.True(File.Exists(_temp.Combine("a", "other.opj")));
    }

    [Fact]
    public async Task ExportLegacy_over_the_originally_opened_opj_still_works_after_Save_As()
    {
        var opj = await WriteBareOpjAsync("original");
        var original = await File.ReadAllBytesAsync(opj, Token);
        var session = await ProjectSession.OpenAsync(opj, Token);
        session.Apply("edit", SetIndex(7));
        await session.SaveAsAsync(_temp.Combine("saved", "game.opproj"), cancellationToken: Token);

        await session.ExportLegacyAsync(opj, Token);

        Assert.Equal(original, await File.ReadAllBytesAsync(opj + ".bak", Token));
        Assert.NotEqual(original, await File.ReadAllBytesAsync(opj, Token));
    }

    [Fact]
    public async Task Save_As_is_committed_even_when_the_token_is_cancelled_after_the_files_were_written()
    {
        var opj = await WriteBareOpjAsync("original");
        var session = await ProjectSession.OpenAsync(opj, Token);
        session.Apply("edit", SetIndex(7));
        var target = _temp.Combine("saved", "game.opproj");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        session.AfterCoreSaveForTests = cts.Cancel;

        await session.SaveAsAsync(target, cancellationToken: cts.Token);

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(Path.GetFullPath(target), session.FilePath);
        Assert.False(session.OpenedAsLayerOnly);
        Assert.False(session.IsDirty);

        // The same Save As again knows the layer file as its own and does not ask about it; so does a plain Save.
        session.AfterCoreSaveForTests = null;
        await session.SaveAsAsync(target, cancellationToken: Token);
        session.Apply("again", SetIndex(9));
        await session.SaveAsync(Token);
        Assert.Equal(9, IndexOfFirstHook((await ProjectFile.LoadDocumentAsync(target, Token)).Project!));
    }

    [Fact]
    public async Task LayerFilesRewrittenBySaveAs_lists_the_shared_layer_files_for_another_directory()
    {
        var project = Sample() with { Layers = [Layer("main"), Layer("base"), Layer("locked") with { ReadOnly = true }] };
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a", project), Token);

        var other = session.LayerFilesRewrittenBySaveAs(_temp.Combine("b", "copy.opproj"));
        var same = session.LayerFilesRewrittenBySaveAs(_temp.Combine("a", "copy.opproj"));

        Assert.Equal([_temp.Combine("a", "main.opj"), _temp.Combine("a", "base.opj")], other);
        Assert.Empty(same);
    }

    [Fact]
    public async Task LayerFilesRewrittenBySaveAs_is_empty_for_the_first_Save_As_of_a_bare_opj_and_lists_the_new_layer_file_afterwards()
    {
        var session = await ProjectSession.OpenAsync(await WriteBareOpjAsync("original"), Token);

        Assert.Empty(session.LayerFilesRewrittenBySaveAs(_temp.Combine("saved", "game.opproj")));
        await session.SaveAsAsync(_temp.Combine("saved", "game.opproj"), cancellationToken: Token);

        Assert.Equal([_temp.Combine("saved", "Rust.opj")], session.LayerFilesRewrittenBySaveAs(_temp.Combine("elsewhere", "game.opproj")));
        Assert.Empty(session.LayerFilesRewrittenBySaveAs(_temp.Combine("saved", "second.opproj")));
    }

    [Fact]
    public async Task LayerFilesRewrittenBySaveAs_rejects_an_empty_path_and_does_no_io()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        var snapshot = _temp.Snapshot();

        Assert.Throws<ArgumentException>(() => session.LayerFilesRewrittenBySaveAs(" "));
        _ = session.LayerFilesRewrittenBySaveAs(_temp.Combine("new-folder", "x.opproj"));

        Assert.Equal(snapshot, _temp.Snapshot());
    }

    [Fact]
    public async Task ExportLegacy_returns_a_diagnostic_for_every_hook_v1_cannot_express()
    {
        var modify = new ModifyHook(HookId.From("Assembly-CSharp.dll", "BasePlayer", _hurt, "Patch"), "Patch", "Patch", null, "_P", "Assembly-CSharp.dll", "BasePlayer", _hurt, "h=", false, null, null, 0, null)
        {
            InjectionIndex = 1,
            IndexBase = IndexBase.Original,
            RemoveCount = 1,
            Instructions = [new InstructionData("ldarg_0", OpType.None, null, false)]
        };
        var layer = Layer("main");
        var project = Sample() with { Layers = [layer with { Manifests = [layer.Manifests[0] with { Hooks = layer.Manifests[0].Hooks.Add(modify) }] }] };
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a", project), Token);

        var diagnostics = await session.ExportLegacyAsync(_temp.Combine("export", "x.opj"), Token);

        Assert.Contains(diagnostics, static d => d.Code == DiagnosticCodes.LegacyExportHookSkipped);
    }

    [Fact]
    public async Task ExportLegacy_refuses_a_path_that_is_not_an_opj()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);

        await Assert.ThrowsAsync<ArgumentException>(async () => await session.ExportLegacyAsync(_temp.Combine("a", "game.opproj"), Token));
    }

    [Fact]
    public async Task Resolved_is_recomputed_after_an_edit()
    {
        var session = await ProjectSession.OpenAsync(await WriteOpprojAsync("a"), Token);
        var first = session.Resolved;
        Assert.Same(first, session.Resolved);
        Assert.Equal(1, ResolvedIndex(first));

        session.Apply("edit", SetIndex(7));

        var second = session.Resolved;
        Assert.NotSame(first, second);
        Assert.Equal(7, ResolvedIndex(second));
        Assert.Same(second, session.Resolved);

        session.Undo();
        Assert.Equal(1, ResolvedIndex(session.Resolved));
    }

    [Fact]
    public async Task A_layer_that_an_edit_added_gets_its_file_from_the_save()
    {
        var opproj = await WriteOpprojAsync("a");
        var session = await ProjectSession.OpenAsync(opproj, Token);
        session.Apply("add a layer", static p => p with { Layers = p.Layers.Add(new Layer("extra", LayerRole.Custom, false, null, [])) });

        await session.SaveAsync(Token);

        Assert.False(session.IsDirty);
        Assert.Equal(["main.opj", "extra.opj"], (await ProjectFile.LoadDocumentAsync(opproj, Token)).LayerPaths);
        Assert.Equal(["main.opj", "extra.opj"], session.Layers.Paths);
    }

    [Fact]
    public async Task Open_does_not_write_anything()
    {
        var opproj = await WriteOpprojAsync("a");
        var opj = await WriteBareOpjAsync("b");
        var snapshot = _temp.Snapshot();

        var one = await ProjectSession.OpenAsync(opproj, Token);
        var two = await ProjectSession.OpenAsync(opj, Token);
        _ = one.Resolved;
        _ = two.Resolved;

        Assert.Equal(snapshot, _temp.Snapshot());
    }

    [Fact]
    public async Task Opens_a_real_Rust_opj_and_saves_it_only_elsewhere()
    {
        var source = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(source) || !File.Exists(source), "OXIDE_TEST_RUST_OPJ is not set.");
        var copy = _temp.Combine("rust", "Rust.opj");
        Directory.CreateDirectory(_temp.Combine("rust"));
        File.Copy(source!, copy);
        var original = await File.ReadAllBytesAsync(copy, Token);

        var session = await ProjectSession.OpenAsync(copy, Token);

        Assert.True(session.OpenedAsLayerOnly);

        // Opening gave 20 clones the category of their first hook; undone, the project is the file's again.
        Assert.True(session.Undo());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.SaveAsync(Token));
        await session.SaveAsAsync(_temp.Combine("saved", "Rust.opproj"), cancellationToken: Token);
        var export = await session.ExportLegacyAsync(_temp.Combine("exported", "Rust.opj"), Token);

        Assert.Equal(original, await File.ReadAllBytesAsync(copy, Token));
        Assert.Empty(export);

        // The v2 file holds the same hooks (the writer puts assemblies and hooks in its own canonical order, so the lists are compared by content).
        var saved = (await ProjectFile.LoadDocumentAsync(_temp.Combine("saved", "Rust.opproj"), Token)).Project!;
        Assert.Equal(HookCount(session.Project), HookCount(saved));
        Assert.Equal(session.Project.Layers[0].Manifests.Select(static m => (m.AssemblyName, m.Hooks.Length, m.Modifiers.Length, m.Fields.Length)).Order(),
            saved.Layers[0].Manifests.Select(static m => (m.AssemblyName, m.Hooks.Length, m.Modifiers.Length, m.Fields.Length)).Order());
        Assert.False(session.IsDirty);

        // Exporting the project that was not modified gives back the bytes that were read.
        Assert.Equal(original, await File.ReadAllBytesAsync(_temp.Combine("exported", "Rust.opj"), Token));
    }

    [Fact]
    public async Task Changed_for_a_save_is_raised_on_the_thread_that_started_it()
    {
        // The listening view-model updates bound properties and commands on this event, which only the UI thread may do, so a save must not raise it on a thread-pool thread.
        var opproj = await WriteOpprojAsync("thread");
        var session = await ProjectSession.OpenAsync(opproj, Token);
        session.Apply("edit", SetIndex(7));
        var raisedOn = new List<int>();
        session.Changed += (_, _) => raisedOn.Add(Environment.CurrentManagedThreadId);

        using var ui = new SingleThreadContext();
        var startedOn = 0;
        await ui.RunAsync(async () =>
        {
            startedOn = Environment.CurrentManagedThreadId;
            await session.SaveAsync(Token);
            session.Apply("another edit", SetIndex(8));
            await session.SaveAsAsync(_temp.Combine("saved-as", "copy.opproj"), overwriteExistingLayerFiles: true, Token);
        });

        Assert.NotEqual(0, startedOn);
        Assert.Equal(3, raisedOn.Count); // the save, the edit, the save as
        Assert.All(raisedOn, thread => Assert.Equal(startedOn, thread));
    }

    /// <summary>
    /// A thread with a synchronization context that runs what is posted to it in order, like a UI thread: an await started on it continues on it.
    /// </summary>
    private sealed class SingleThreadContext : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        private readonly Thread _thread;

        public SingleThreadContext()
        {
            _thread = new Thread(Loop) { IsBackground = true };
            _thread.Start();
        }

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public Task RunAsync(Func<Task> body)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(
                async _ =>
                {
                    try
                    {
                        await body();
                        done.SetResult();
                    }
                    catch (Exception e)
                    {
                        done.SetException(e);
                    }
                },
                null);

            return done.Task;
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(10));
            _queue.Dispose();
        }

        private void Loop()
        {
            SetSynchronizationContext(this);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        }
    }
}
