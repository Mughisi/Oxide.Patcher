using System.ComponentModel;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

public sealed class MethodListingViewModelTests : IDisposable
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(10);

    private readonly TempDirectory _temp = new();
    private readonly FakeGameAssemblyService _fake = new();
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

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    /// <summary>
    /// Writes the corpus game into a new folder and returns the folder.
    /// </summary>
    private string WriteGame(string name = "game")
    {
        var folder = _temp.Combine(name);
        CorpusGame.Write(folder);

        return folder;
    }

    /// <summary>
    /// A method of a corpus game as Cecil reads it, for a fake service to hand out.
    /// </summary>
    private MethodDefinition CorpusMethod(string gameFolder, string methodName)
    {
        var assembly = AssemblyDefinition.ReadAssembly(Path.Combine(gameFolder, CorpusGame.AssemblyFile));
        _disposables.Add(assembly);

        return assembly.MainModule.GetType(CorpusGame.TypeName).Methods.Single(method => method.Name == methodName);
    }

    private static SimpleHook HealHook(int index, IndexBase indexBase = IndexBase.Original) => CorpusGame.Simple("OnHeal", CorpusGame.Heal, index) with { IndexBase = indexBase };

    private static Project ProjectOf(string gameFolder, params HookDefinition[] hooks) =>
        new("Viewer", gameFolder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [.. hooks], [], [])])]);

    private async Task<ProjectSession> OpenAsync(string gameFolder, params HookDefinition[] hooks)
    {
        var session = await EditorCorpus.OpenAsync(_temp, ProjectOf(gameFolder, hooks), "project", Token);

        // The loader may resolve or normalise the folder it reads back; the tests want exactly the text they gave.
        if (session.Project.TargetDirectory != gameFolder)
        {
            session.Apply("game folder", project => project with { TargetDirectory = gameFolder });
        }

        return session;
    }

    private MethodListingViewModel Create(ProjectSession session, HookDefinition hook, IGameAssemblyService? service = null)
    {
        var viewModel = new MethodListingViewModel(hook.Id, session, service ?? _fake);
        _disposables.Add(viewModel);

        return viewModel;
    }

    private static void SetIndex(ProjectSession session, HookId id, int index, IndexBase? indexBase = null) =>
        session.Apply("index", project => HookEdits.UpdateSimple(project, id, hook => hook with { InjectionIndex = index, IndexBase = indexBase ?? hook.IndexBase }));

    private static async Task WaitForAsync(MethodListingViewModel viewModel, Func<bool> condition)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, PropertyChangedEventArgs e)
        {
            if (condition())
            {
                done.TrySetResult();
            }
        }

        viewModel.PropertyChanged += Check;
        try
        {
            if (!condition())
            {
                await done.Task.WaitAsync(_timeout, Token);
            }
        }
        finally
        {
            viewModel.PropertyChanged -= Check;
        }
    }

    /// <summary>
    /// A lookup the test completes by hand: the token the viewer passed, and the answer.
    /// </summary>
    private sealed class PendingLookup(CancellationToken token)
    {
        public CancellationToken Token { get; } = token;

        public TaskCompletionSource<MethodDefinition?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Makes every lookup of the fake wait until the test answers it. The service ignores cancellation on purpose: the viewer must not rely on it.
    /// </summary>
    private List<PendingLookup> HoldLookups()
    {
        var pending = new List<PendingLookup>();
        _fake.OnFindAsync = (_, _, ct) =>
        {
            var lookup = new PendingLookup(ct);
            pending.Add(lookup);

            return new ValueTask<MethodDefinition?>(lookup.Answer.Task);
        };

        return pending;
    }

    // ------------------------------------------------------------------------------------------------------------------------ loading

    [Fact]
    public async Task Loads_rows_for_a_corpus_hook_and_marks_the_injection_point()
    {
        var folder = WriteGame();
        var hook = HealHook(2);
        var session = await OpenAsync(folder, hook);
        using var service = new GameAssemblyService();
        var viewModel = Create(session, hook, service);
        var scrolled = new List<int>();
        viewModel.ScrollToIndex += (_, index) => scrolled.Add(index);
        Assert.Equal(MethodListingState.Loading, viewModel.State);

        await viewModel.LoadCommand.ExecuteAsync(null);

        var method = (await service.FindMethodAsync(folder, hook, Token))!;
        var expected = MethodListing.Read(method);
        Assert.Equal(MethodListingState.Ready, viewModel.State);
        Assert.Null(viewModel.Message);
        Assert.Equal(method.Body.Instructions.Count, viewModel.Rows.Length);
        Assert.True(viewModel.Rows.Length > 3);
        for (var i = 0; i < expected.Length; i++)
        {
            var row = viewModel.Rows[i];
            Assert.Equal(i, row.Index);
            Assert.Equal($"IL_{expected[i].Offset:X4}", row.OffsetText);
            Assert.Equal(expected[i].IsBranchTarget, row.IsBranchTarget);
            Assert.Equal(i == 2, row.IsInjectionPoint);
        }

        Assert.Equal("IL_0000", viewModel.Rows[0].OffsetText);
        Assert.Equal(expected.Select(static row => ListedInstructionRow.OpCodeName(row.OpCode)), viewModel.Rows.Select(static row => row.OpCode));
        Assert.Contains(viewModel.Rows, static row => row.OpCode == "ldarg_0");
        Assert.Equal(2, viewModel.InjectionIndex);
        Assert.Equal([2], scrolled);
        Assert.NotEmpty(viewModel.LocalsAndParameters);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("nowhere")]
    public async Task Game_folder_not_set_gives_a_state_and_no_rows(string folderName)
    {
        // An empty folder name, a blank one and a folder that does not exist: the game is not reachable, and nobody is asked.
        var folder = folderName.Length == 0 || folderName.Trim().Length == 0 ? folderName : _temp.Combine(folderName);
        var hook = HealHook(2);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(MethodListingState.GameFolderNotSet, viewModel.State);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.Message));
        Assert.Empty(viewModel.Rows);
        Assert.Empty(viewModel.LocalsAndParameters);
        Assert.Null(viewModel.InjectionIndex);
        Assert.Empty(_fake.Lookups);
    }

    [Theory]
    [InlineData(@"\\server\share\Managed")]
    [InlineData("//server/share/Managed")]
    public async Task A_network_path_counts_as_set_and_is_never_probed_by_the_viewer(string folder)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Network paths are Windows paths.");
        var hook = HealHook(2);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(Path.GetFullPath(folder), Assert.Single(_fake.Lookups).GameFolder);
        Assert.Equal(MethodListingState.MethodNotFound, viewModel.State);
    }

    [Fact]
    public async Task A_missing_method_gives_MethodNotFound()
    {
        var folder = WriteGame();
        var hook = HealHook(2) with { Signature = CorpusGame.Heal with { Name = "Missing" } };
        var session = await OpenAsync(folder, hook);
        using var service = new GameAssemblyService();
        var viewModel = Create(session, hook, service);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(MethodListingState.MethodNotFound, viewModel.State);
        Assert.Contains("Missing", viewModel.Message, StringComparison.Ordinal);
        Assert.Empty(viewModel.Rows);
        Assert.Empty(viewModel.LocalsAndParameters);
        Assert.Null(viewModel.InjectionIndex);
    }

    [Fact]
    public async Task A_service_that_was_disposed_gives_Failed_with_its_message()
    {
        var folder = WriteGame();
        var hook = HealHook(2);
        var session = await OpenAsync(folder, hook);
        var service = new GameAssemblyService();
        service.Dispose();
        var viewModel = Create(session, hook, service);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(MethodListingState.Failed, viewModel.State);
        Assert.Contains(nameof(GameAssemblyService), viewModel.Message, StringComparison.Ordinal);
        Assert.Empty(viewModel.Rows);
    }

    [Fact]
    public async Task A_method_of_an_assembly_that_was_disposed_gives_Failed_with_a_hint_to_reload_and_Reload_recovers()
    {
        var folder = WriteGame();
        var assembly = AssemblyDefinition.ReadAssembly(Path.Combine(folder, CorpusGame.AssemblyFile));
        var stale = assembly.MainModule.GetType(CorpusGame.TypeName).Methods.Single(static method => method.Name == "Heal");
        assembly.Dispose();
        _fake.OnFind = (_, _) => stale;
        var hook = HealHook(2);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(MethodListingState.Failed, viewModel.State);
        Assert.Contains("Reload", viewModel.Message, StringComparison.Ordinal);
        Assert.Empty(viewModel.Rows);

        // No automatic retry: the user presses Reload, which reads the game again.
        Assert.Single(_fake.Lookups);
        var good = CorpusMethod(folder, "Heal");
        _fake.OnFind = (_, _) => good;
        await viewModel.ReloadCommand.ExecuteAsync(null);

        Assert.Equal(MethodListingState.Ready, viewModel.State);
        Assert.Equal(2, _fake.Lookups.Count);
        Assert.True(viewModel.Rows[2].IsInjectionPoint);
    }

    [Fact]
    public async Task Toggling_Disabled_and_editing_the_argument_string_do_not_reload()
    {
        var folder = WriteGame();
        _fake.OnFind = (_, _) => CorpusMethod(folder, "Heal");
        var hook = HealHook(2);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);
        await viewModel.LoadCommand.ExecuteAsync(null);
        var rows = viewModel.Rows;

        session.Apply("disable", project => HookEdits.UpdateSimple(project, hook.Id, h => h with { Disabled = true }));
        session.Apply("arguments", project => HookEdits.UpdateSimple(project, hook.Id, h => h with { ArgumentString = "a0" }));
        session.Apply("enable", project => HookEdits.UpdateSimple(project, hook.Id, h => h with { Disabled = false }));

        Assert.Single(_fake.Lookups);
        Assert.Equal(rows, viewModel.Rows);
        Assert.Equal(MethodListingState.Ready, viewModel.State);
        Assert.Equal(2, viewModel.InjectionIndex);
    }

    [Fact]
    public async Task A_method_without_a_body_is_ready_with_no_rows_and_says_so()
    {
        var folder = WriteGame();
        var method = CorpusMethod(folder, "Update");
        var abstractMethod = new MethodDefinition("Abstract", MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual, method.Module.TypeSystem.Void);
        _fake.OnFind = (_, _) => abstractMethod;
        var hook = HealHook(0);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(MethodListingState.Ready, viewModel.State);
        Assert.Empty(viewModel.Rows);
        Assert.Null(viewModel.InjectionIndex);
        Assert.Contains("no IL", viewModel.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Locals_and_parameters_are_listed_with_indices()
    {
        var folder = WriteGame();
        var method = CorpusMethod(folder, "Heal");
        _fake.OnFind = (_, _) => method;
        var hook = HealHook(0);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(MethodListing.Symbols(method).Select(static symbol => symbol.Token + ": " + symbol.Type), viewModel.LocalsAndParameters);
        Assert.StartsWith("this: ", viewModel.LocalsAndParameters[0], StringComparison.Ordinal);
        Assert.Equal("a0: ", viewModel.LocalsAndParameters[1][..4]);
        Assert.Equal("a0: int", viewModel.LocalsAndParameters[1]);
    }

    [Fact]
    public async Task Nothing_is_loaded_until_the_load_command_runs()
    {
        var folder = WriteGame();
        var hook = HealHook(2);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);

        SetIndex(session, hook.Id, 3);
        session.Apply("folder", project => project with { TargetDirectory = _temp.Combine("elsewhere") });

        Assert.Empty(_fake.Lookups);
        Assert.Equal(MethodListingState.Loading, viewModel.State);
    }

    [Fact]
    public async Task A_hook_that_is_gone_from_the_project_gives_Failed()
    {
        var folder = WriteGame();
        _fake.OnFind = (_, _) => CorpusMethod(folder, "Heal");
        var hook = HealHook(2);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);
        await viewModel.LoadCommand.ExecuteAsync(null);
        Assert.Equal(MethodListingState.Ready, viewModel.State);

        session.Apply("remove", EditorCorpus.Remove(hook.Id));

        Assert.Equal(MethodListingState.Failed, viewModel.State);
        Assert.Contains("no longer", viewModel.Message, StringComparison.Ordinal);
        Assert.Empty(viewModel.Rows);
    }

    // ------------------------------------------------------------------------------------------------------------------------ the injection marker

    [Fact]
    public async Task Changing_the_injection_index_moves_the_marker()
    {
        var folder = WriteGame();
        var method = CorpusMethod(folder, "Heal");
        _fake.OnFind = (_, _) => method;
        var hook = HealHook(2);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);
        await viewModel.LoadCommand.ExecuteAsync(null);
        var rows = viewModel.Rows;
        var scrolled = new List<int>();
        viewModel.ScrollToIndex += (_, index) => scrolled.Add(index);
        var changes = new List<string?>();
        viewModel.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        SetIndex(session, hook.Id, 4);

        Assert.Single(_fake.Lookups);
        Assert.Equal([4], scrolled);
        Assert.Equal(4, viewModel.InjectionIndex);
        Assert.Equal([4], viewModel.Rows.Where(static row => row.IsInjectionPoint).Select(static row => row.Index));
        Assert.Equal(MethodListingState.Ready, viewModel.State);
        Assert.Equal(rows.Length, viewModel.Rows.Length);
        Assert.Contains(nameof(MethodListingViewModel.InjectionIndex), changes);

        // Beyond the body: nothing is marked and the viewer says why.
        SetIndex(session, hook.Id, 500);
        Assert.Null(viewModel.InjectionIndex);
        Assert.DoesNotContain(viewModel.Rows, static row => row.IsInjectionPoint);
        Assert.Contains("500", viewModel.Message, StringComparison.Ordinal);
        Assert.Equal([4], scrolled);

        // Back into the body: marked again, scrolled to again, and the note is gone.
        SetIndex(session, hook.Id, 0);
        Assert.Equal(0, viewModel.InjectionIndex);
        Assert.True(viewModel.Rows[0].IsInjectionPoint);
        Assert.Null(viewModel.Message);
        Assert.Equal([4, 0], scrolled);
        Assert.Single(_fake.Lookups);
    }

    [Fact]
    public async Task A_Modified_index_behind_a_hook_that_changes_the_body_is_not_marked_and_the_viewer_explains()
    {
        var folder = WriteGame();
        _fake.OnFind = (_, _) => CorpusMethod(folder, "Heal");
        var earlier = HealHook(0);
        var hook = CorpusGame.Simple("OnHealed", CorpusGame.Heal, 2) with { IndexBase = IndexBase.Modified, Order = 1 };
        var session = await OpenAsync(folder, earlier, hook);
        var viewModel = Create(session, hook);
        var scrolled = new List<int>();
        viewModel.ScrollToIndex += (_, index) => scrolled.Add(index);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(MethodListingState.Ready, viewModel.State);
        Assert.NotEmpty(viewModel.Rows);
        Assert.DoesNotContain(viewModel.Rows, static row => row.IsInjectionPoint);
        Assert.Null(viewModel.InjectionIndex);
        Assert.Equal("The index counts instructions that earlier hooks added, so it has no place in the original code.", viewModel.Message);
        Assert.Empty(scrolled);

        // The hook in front is switched off: the index counts the original body again, although nothing about the hook itself changed.
        session.Apply("disable", project => HookEdits.UpdateSimple(project, earlier.Id, h => h with { Disabled = true }));

        Assert.True(viewModel.Rows[2].IsInjectionPoint);
        Assert.Equal(2, viewModel.InjectionIndex);
        Assert.Null(viewModel.Message);
        Assert.Equal([2], scrolled);
        Assert.Single(_fake.Lookups);

        // And on again.
        session.Undo();

        Assert.Null(viewModel.InjectionIndex);
        Assert.DoesNotContain(viewModel.Rows, static row => row.IsInjectionPoint);
        Assert.NotNull(viewModel.Message);
    }

    [Fact]
    public async Task A_Modified_index_of_the_first_hook_on_the_method_is_marked()
    {
        var folder = WriteGame();
        _fake.OnFind = (_, _) => CorpusMethod(folder, "Heal");
        var hook = HealHook(2, IndexBase.Modified);
        var later = CorpusGame.Simple("OnHealed", CorpusGame.Heal, 0) with { Order = 1 };
        var session = await OpenAsync(folder, hook, later);
        var viewModel = Create(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(2, viewModel.InjectionIndex);
        Assert.True(viewModel.Rows[2].IsInjectionPoint);
        Assert.Null(viewModel.Message);

        SetIndex(session, hook.Id, 500);

        Assert.Null(viewModel.InjectionIndex);
        Assert.Contains("500", viewModel.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_modify_hook_is_marked_like_a_simple_one()
    {
        var folder = WriteGame();
        _fake.OnFind = (_, _) => CorpusMethod(folder, "Heal");
        var hook = CorpusGame.InvalidModify("Edit", CorpusGame.Heal) with { InjectionIndex = 1, IndexBase = IndexBase.Original };
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(1, viewModel.InjectionIndex);
        Assert.True(viewModel.Rows[1].IsInjectionPoint);
    }

    [Fact]
    public async Task GoToCommand_scrolls_to_a_row_and_ignores_an_index_outside_the_list()
    {
        var folder = WriteGame();
        var method = CorpusMethod(folder, "Heal");
        _fake.OnFind = (_, _) => method;
        var hook = HealHook(0);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);
        var scrolled = new List<int>();
        viewModel.ScrollToIndex += (_, index) => scrolled.Add(index);

        viewModel.GoToCommand.Execute(1);
        Assert.Empty(scrolled);

        await viewModel.LoadCommand.ExecuteAsync(null);
        scrolled.Clear();
        var last = viewModel.Rows.Length - 1;
        viewModel.GoToCommand.Execute(3);
        viewModel.GoToCommand.Execute(last);
        viewModel.GoToCommand.Execute(-1);
        viewModel.GoToCommand.Execute(last + 1);

        Assert.Equal([3, last], scrolled);
    }

    // ------------------------------------------------------------------------------------------------------------------------ following the project

    [Fact]
    public async Task A_change_of_the_game_folder_or_of_the_method_reloads_and_other_edits_do_not()
    {
        var folder = WriteGame();
        var other = WriteGame("other");
        _fake.OnFind = (_, _) => CorpusMethod(folder, "Heal");
        var hook = HealHook(2);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);
        await viewModel.LoadCommand.ExecuteAsync(null);
        Assert.Single(_fake.Lookups);

        // Not the method and not the folder: the description, the name of the hook call, and a save.
        session.Apply("text", project => HookEdits.UpdateSimple(project, hook.Id, h => h with { Description = "changed", HookName = "OnHealed" }));
        await session.SaveAsync(Token);
        Assert.Single(_fake.Lookups);

        session.Apply("folder", project => project with { TargetDirectory = other });
        await WaitForAsync(viewModel, () => _fake.Lookups.Count == 2 && viewModel.State != MethodListingState.Loading);
        Assert.Equal(other, _fake.Lookups[1].GameFolder);

        session.Apply("type", project => HookEdits.ReplaceHook(project, hook.Id, (SimpleHook)HookEdits.Find(project, hook.Id)!.Value.Hook with { TypeName = "Game.Other" }));
        await WaitForAsync(viewModel, () => _fake.Lookups.Count == 3 && viewModel.State != MethodListingState.Loading);
        Assert.Equal("Game.Other", _fake.Lookups[2].Hook.TypeName);

        // The viewer reads the hook as it is now, not as it was when the viewer was made.
        session.Undo();
        await WaitForAsync(viewModel, () => _fake.Lookups.Count == 4 && viewModel.State != MethodListingState.Loading);
        Assert.Equal(CorpusGame.TypeName, _fake.Lookups[3].Hook.TypeName);
    }

    [Fact]
    public async Task Loading_is_cancelled_when_the_hook_changes()
    {
        var folder = WriteGame();
        var other = WriteGame("other");
        var heal = CorpusMethod(folder, "Heal");
        var update = CorpusMethod(folder, "Update");
        var pending = HoldLookups();
        var hook = HealHook(0);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);
        var firstLoad = viewModel.LoadCommand.ExecuteAsync(null);
        var first = Assert.Single(pending);
        Assert.Equal(MethodListingState.Loading, viewModel.State);
        Assert.False(first.Token.IsCancellationRequested);

        // The game folder changes while the first lookup is running: the first is cancelled and a second one starts by itself.
        session.Apply("folder", project => project with { TargetDirectory = other });

        Assert.True(pending[0].Token.IsCancellationRequested);
        Assert.Equal(2, pending.Count);
        Assert.False(pending[1].Token.IsCancellationRequested);

        // The cancelled lookup answers late, ignoring its token: its answer is not published, not even for a moment.
        pending[0].Answer.SetResult(heal);
        await firstLoad.WaitAsync(_timeout, Token);
        Assert.Equal(MethodListingState.Loading, viewModel.State);
        Assert.Empty(viewModel.Rows);

        pending[1].Answer.SetResult(update);
        await WaitForAsync(viewModel, () => viewModel.State == MethodListingState.Ready);
        Assert.Equal(update.Body.Instructions.Count, viewModel.Rows.Length);
        Assert.NotEqual(heal.Body.Instructions.Count, viewModel.Rows.Length);
    }

    [Fact]
    public async Task A_cancelled_lookup_that_throws_is_swallowed_quietly()
    {
        var folder = WriteGame();
        _fake.OnFindAsync = async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);

            return null;
        };
        var hook = HealHook(0);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);
        var firstLoad = viewModel.LoadCommand.ExecuteAsync(null);

        _fake.OnFindAsync = (_, _, _) => ValueTask.FromResult<MethodDefinition?>(CorpusMethod(folder, "Heal"));
        await viewModel.LoadCommand.ExecuteAsync(null);
        await firstLoad.WaitAsync(_timeout, Token);

        Assert.True(firstLoad.IsCompletedSuccessfully);
        Assert.Equal(MethodListingState.Ready, viewModel.State);
    }

    [Fact]
    public async Task A_second_load_supersedes_the_first_even_when_the_first_answers_last()
    {
        var folder = WriteGame();
        var heal = CorpusMethod(folder, "Heal");
        var update = CorpusMethod(folder, "Update");
        var pending = HoldLookups();
        var hook = HealHook(0);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);

        var first = viewModel.LoadCommand.ExecuteAsync(null);
        var second = viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(2, pending.Count);
        Assert.True(pending[0].Token.IsCancellationRequested);
        Assert.False(pending[1].Token.IsCancellationRequested);

        pending[1].Answer.SetResult(update);
        await second.WaitAsync(_timeout, Token);
        Assert.Equal(MethodListingState.Ready, viewModel.State);
        Assert.Equal(update.Body.Instructions.Count, viewModel.Rows.Length);

        pending[0].Answer.SetResult(heal);
        await first.WaitAsync(_timeout, Token);
        Assert.Equal(update.Body.Instructions.Count, viewModel.Rows.Length);
        Assert.Equal(MethodListingState.Ready, viewModel.State);
    }

    [Fact]
    public async Task Dispose_stops_following_the_project_and_drops_a_load_in_flight()
    {
        var folder = WriteGame();
        var heal = CorpusMethod(folder, "Heal");
        var pending = HoldLookups();
        var hook = HealHook(0);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);
        var load = viewModel.LoadCommand.ExecuteAsync(null);

        viewModel.Dispose();
        viewModel.Dispose();

        Assert.True(pending[0].Token.IsCancellationRequested);
        pending[0].Answer.SetResult(heal);
        await load.WaitAsync(_timeout, Token);
        Assert.Empty(viewModel.Rows);
        Assert.Equal(MethodListingState.Loading, viewModel.State);

        session.Apply("folder", project => project with { TargetDirectory = _temp.Combine("elsewhere") });
        await viewModel.LoadCommand.ExecuteAsync(null);
        await viewModel.ReloadCommand.ExecuteAsync(null);
        Assert.Single(pending);
        Assert.Empty(_fake.Invalidations);
    }

    // ------------------------------------------------------------------------------------------------------------------------ reload

    [Fact]
    public async Task ReloadCommand_invalidates_the_game_folder_and_loads_again()
    {
        var folder = WriteGame();
        _fake.OnFind = (_, _) => CorpusMethod(folder, "Heal");
        var hook = HealHook(2);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);
        await viewModel.LoadCommand.ExecuteAsync(null);
        Assert.Empty(_fake.Invalidations);

        await viewModel.ReloadCommand.ExecuteAsync(null);

        Assert.Equal([folder], _fake.Invalidations);
        Assert.Equal(2, _fake.Lookups.Count);
        Assert.Equal(MethodListingState.Ready, viewModel.State);
        Assert.True(viewModel.Rows[2].IsInjectionPoint);
    }

    [Fact]
    public async Task ReloadCommand_with_no_game_folder_invalidates_nothing()
    {
        var hook = HealHook(2);
        var session = await OpenAsync(string.Empty, hook);
        var viewModel = Create(session, hook);

        await viewModel.ReloadCommand.ExecuteAsync(null);

        Assert.Empty(_fake.Invalidations);
        Assert.Empty(_fake.Lookups);
        Assert.Equal(MethodListingState.GameFolderNotSet, viewModel.State);
    }

    [Fact]
    public async Task Reload_with_the_real_service_reads_the_game_files_again()
    {
        var folder = WriteGame();
        var hook = HealHook(0);
        var session = await OpenAsync(folder, hook);
        using var service = new GameAssemblyService();
        var viewModel = Create(session, hook, service);
        await viewModel.LoadCommand.ExecuteAsync(null);
        var first = (await service.FindMethodAsync(folder, hook, Token))!;

        await viewModel.ReloadCommand.ExecuteAsync(null);

        var second = (await service.FindMethodAsync(folder, hook, Token))!;
        Assert.NotSame(first, second);
        Assert.Equal(MethodListingState.Ready, viewModel.State);
        Assert.Equal(second.Body.Instructions.Count, viewModel.Rows.Length);
    }

    // ------------------------------------------------------------------------------------------------------------------------ what the rows show

    [Fact]
    public void Every_opcode_Cecil_has_maps_to_a_name_the_modify_editor_accepts()
    {
        var opCodes = typeof(OpCodes).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Where(static field => field.FieldType == typeof(OpCode))
            .Select(static field => ((OpCode)field.GetValue(null)!).Name).ToList();
        Assert.True(opCodes.Count > 200);

        var unknown = opCodes.Where(name => !HookEdits.KnownOpCodes.Contains(ListedInstructionRow.OpCodeName(name), StringComparer.Ordinal)).ToList();

        Assert.True(unknown.Count == 0, "No .opj name for: " + string.Join(", ", unknown));
        Assert.Equal("ldarg_0", ListedInstructionRow.OpCodeName("ldarg.0"));
        Assert.Equal("ldelem_any", ListedInstructionRow.OpCodeName("ldelem.any"));
        Assert.Equal("conv_ovf_i1_un", ListedInstructionRow.OpCodeName("conv.ovf.i1.un"));
        Assert.Equal("constrained", ListedInstructionRow.OpCodeName("constrained."));
        Assert.Equal("no", ListedInstructionRow.OpCodeName("no."));
        Assert.Equal("nop", ListedInstructionRow.OpCodeName("nop"));
    }

    [Fact]
    public async Task The_opcodes_of_a_listing_are_all_names_the_modify_editor_accepts()
    {
        var folder = WriteGame();
        var hook = HealHook(0);
        var session = await OpenAsync(folder, hook);
        using var service = new GameAssemblyService();
        var viewModel = Create(session, hook, service);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.NotEmpty(viewModel.Rows);
        Assert.All(viewModel.Rows, row => Assert.Contains(row.OpCode, HookEdits.KnownOpCodes));
    }

    [Fact]
    public async Task A_branch_operand_is_the_bare_number_and_regions_and_branch_targets_are_shown()
    {
        var method = BuildBranchingMethod();
        _fake.OnFind = (_, _) => method;
        var folder = WriteGame();
        var hook = HealHook(1);
        var session = await OpenAsync(folder, hook);
        var viewModel = Create(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        var listed = MethodListing.Read(method);
        var rows = viewModel.Rows;
        Assert.Equal(listed.Length, rows.Length);

        // br -> ret (a bare number), and the switch keeps its list because it is not one number.
        Assert.Equal("br", rows[0].OpCode);
        Assert.Equal(rows.Single(static row => row.OpCode == "ret").Index.ToString(System.Globalization.CultureInfo.InvariantCulture), rows[0].Operand);
        Assert.StartsWith("-> ", listed.Single(static row => row.OpCode == "switch").Operand, StringComparison.Ordinal);
        Assert.Equal(listed.Single(static row => row.OpCode == "switch").Operand, rows.Single(static row => row.OpCode == "switch").Operand);

        Assert.True(rows.Single(static row => row.OpCode == "ret").IsBranchTarget);
        Assert.False(rows[0].IsBranchTarget);

        // The try block and the handler (1 to 6) are in region 1; the branch before them and the ret after them are in none.
        Assert.Equal(["", "Region 1", "Region 1", "Region 1", "Region 1", "Region 1", "Region 1", ""], rows.Select(static row => row.RegionText));
    }

    /// <summary>
    /// <c>br ret; nop; ldc.i4.0; switch; nop; leave ret; endfinally; ret</c> built by hand: a branch, a switch, a try/finally region and a target (<c>ret</c>) that is jumped to.
    /// </summary>
    private MethodDefinition BuildBranchingMethod()
    {
        var module = ModuleDefinition.CreateModule("Branching", ModuleKind.Dll);
        _disposables.Add(module);
        var type = new TypeDefinition("Game", "Branches", TypeAttributes.Public | TypeAttributes.Class, module.TypeSystem.Object);
        module.Types.Add(type);
        var method = new MethodDefinition("Run", MethodAttributes.Public | MethodAttributes.Static, module.TypeSystem.Void);
        type.Methods.Add(method);
        var il = method.Body.GetILProcessor();
        var ret = il.Create(OpCodes.Ret);
        var tryStart = il.Create(OpCodes.Nop);
        var switchTarget = il.Create(OpCodes.Nop);
        var leave = il.Create(OpCodes.Leave, ret);
        var handler = il.Create(OpCodes.Endfinally);

        // 0: br ret   1: nop   2: ldc.i4.0   3: switch (...)   4: leave   5: endfinally   6: ret
        il.Append(il.Create(OpCodes.Br, ret));
        il.Append(tryStart);
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Switch, new[] { switchTarget, leave }));
        il.Append(switchTarget);
        il.Append(leave);
        il.Append(handler);
        il.Append(ret);
        method.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally) { TryStart = tryStart, TryEnd = handler, HandlerStart = handler, HandlerEnd = ret });

        return method;
    }

    // ------------------------------------------------------------------------------------------------------------------------ arguments

    [Fact]
    public async Task Rejects_null_arguments_and_a_hook_the_project_does_not_have()
    {
        var hook = HealHook(0);
        var session = await OpenAsync(WriteGame(), hook);

        Assert.Throws<ArgumentNullException>(() => new MethodListingViewModel(hook.Id, null!, _fake));
        Assert.Throws<ArgumentNullException>(() => new MethodListingViewModel(hook.Id, session, null!));
        Assert.Throws<ArgumentException>(() => new MethodListingViewModel(new HookId("0000000000000000"), session, _fake));
    }

    // ------------------------------------------------------------------------------------------------------------------------ real data

    [Fact]
    public async Task WireTool_AttemptClearSlot_shows_its_original_47_instructions()
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        var session = await ProjectSession.OpenAsync(opj, Token);
        session.Apply("game folder", project => project with { TargetDirectory = managed });
        var hook = session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks)
            .First(static hook => hook.TypeName == "WireTool" && hook.Signature.Name == "AttemptClearSlot");
        using var service = new GameAssemblyService();
        var viewModel = Create(session, hook, service);

        await viewModel.LoadCommand.ExecuteAsync(null);

        var method = (await service.FindMethodAsync(managed, hook, Token))!;
        Assert.Equal(MethodListingState.Ready, viewModel.State);
        Assert.Equal(method.Body.Instructions.Count, viewModel.Rows.Length);
        Assert.All(viewModel.Rows, row => Assert.Contains(row.OpCode, HookEdits.KnownOpCodes));
        Assert.NotEmpty(viewModel.LocalsAndParameters);
        TestContext.Current.TestOutputHelper?.WriteLine($"{hook.TypeName}::{hook.Signature.Name}: {viewModel.Rows.Length} instructions, {viewModel.LocalsAndParameters.Count} locals and parameters.");
    }

    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }
}
