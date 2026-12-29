using System.ComponentModel;
using Mono.Cecil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// How the editor shell gives each hook tab its original-IL viewer (<see cref="HookEditorViewModel.OriginalIl"/>).
/// </summary>
public sealed class EditorOriginalIlTests : IDisposable
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(10);

    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeFilePickerService _picker = new();
    private readonly FakeWindowService _windows = new();
    private readonly FakeGameAssemblyService _assemblies = new();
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

    /// <summary>
    /// An editor over the corpus project whose game folder exists; every lookup of the fake finds the same method.
    /// </summary>
    private async Task<(ProjectSession Session, EditorViewModel Editor, string GameFolder)> CreateAsync()
    {
        var gameFolder = _temp.Combine("game");
        CorpusGame.Write(gameFolder);
        var assembly = AssemblyDefinition.ReadAssembly(Path.Combine(gameFolder, CorpusGame.AssemblyFile));
        _disposables.Add(assembly);
        var method = assembly.MainModule.GetType(CorpusGame.TypeName).Methods.Single(static m => m.Name == "Heal");
        _assemblies.OnFind = (_, _) => method;

        var session = await EditorCorpus.OpenAsync(_temp, EditorCorpus.Project() with { TargetDirectory = gameFolder }, "project", Token);
        var editor = new EditorViewModel(session, _dialogs, _picker, _windows, _assemblies, new FakePatchRunner());
        _disposables.Add(editor);

        return (session, editor, gameFolder);
    }

    /// <summary>
    /// A game folder that exists, so that a viewer that follows the project looks the method up in it.
    /// </summary>
    private string AnotherGameFolder()
    {
        var folder = _temp.Combine("elsewhere");
        Directory.CreateDirectory(folder);

        return folder;
    }

    private static HookId IdOf(EditorViewModel editor, string name) => editor.HookList.Items.Single(item => item.Name == name).Id;

    private static MethodListingViewModel? ViewerOf(EditorViewModel editor, string name) =>
        Assert.IsAssignableFrom<HookEditorViewModel>(editor.Tabs.Single(tab => tab.HookId == IdOf(editor, name)).Content).OriginalIl;

    private static async Task WaitForReadyAsync(MethodListingViewModel viewer)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, PropertyChangedEventArgs e)
        {
            if (viewer.State == MethodListingState.Ready)
            {
                done.TrySetResult();
            }
        }

        viewer.PropertyChanged += Check;
        try
        {
            if (viewer.State != MethodListingState.Ready)
            {
                await done.Task.WaitAsync(_timeout, Token);
            }
        }
        finally
        {
            viewer.PropertyChanged -= Check;
        }
    }

    [Fact]
    public async Task Opening_a_simple_or_modify_tab_gives_it_a_viewer_that_loads()
    {
        var (_, editor, gameFolder) = await CreateAsync();

        editor.OpenHookCommand.Execute(IdOf(editor, "OnPlayerHurt"));
        editor.OpenHookCommand.Execute(IdOf(editor, "OnPlayerInit"));

        var simple = ViewerOf(editor, "OnPlayerHurt");
        var modify = ViewerOf(editor, "OnPlayerInit");
        Assert.NotNull(simple);
        Assert.NotNull(modify);
        Assert.NotSame(simple, modify);
        await WaitForReadyAsync(simple);
        await WaitForReadyAsync(modify);
        Assert.NotEmpty(simple.Rows);
        Assert.Equal(2, _assemblies.Lookups.Count);
        Assert.All(_assemblies.Lookups, lookup => Assert.Equal(gameFolder, lookup.GameFolder));
        Assert.Equal(["OnPlayerHurt", "OnPlayerInit"], _assemblies.Lookups.Select(static lookup => lookup.Hook.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_initialize_oxide_hook_has_no_viewer_and_nothing_is_looked_up()
    {
        var (_, editor, _) = await CreateAsync();

        editor.OpenHookCommand.Execute(IdOf(editor, "InitOxide"));

        Assert.IsType<InitOxideHookViewModel>(editor.SelectedTab!.Content);
        Assert.Null(ViewerOf(editor, "InitOxide"));
        Assert.Empty(_assemblies.Lookups);
    }

    [Fact]
    public async Task Focusing_a_tab_again_does_not_load_again_and_closing_it_stops_its_viewer()
    {
        var (session, editor, _) = await CreateAsync();
        var hurt = IdOf(editor, "OnPlayerHurt");
        editor.OpenHookCommand.Execute(hurt);
        var viewer = ViewerOf(editor, "OnPlayerHurt")!;
        await WaitForReadyAsync(viewer);

        editor.OpenHookCommand.Execute(IdOf(editor, "OnPlayerInit"));
        editor.OpenHookCommand.Execute(hurt);
        Assert.Same(viewer, ViewerOf(editor, "OnPlayerHurt"));
        var lookups = _assemblies.Lookups.Count(static lookup => lookup.Hook.Name == "OnPlayerHurt");
        Assert.Equal(1, lookups);

        // A closed tab no longer follows the project: its viewer would look the method up again for a new game folder.
        editor.CloseTabCommand.Execute(editor.Tabs.Single(tab => tab.HookId == hurt));
        var before = _assemblies.Lookups.Count;
        session.Apply("folder", project => project with { TargetDirectory = AnotherGameFolder() });

        Assert.Equal(1, _assemblies.Lookups.Count - before);
        Assert.Equal("OnPlayerInit", _assemblies.Lookups[^1].Hook.Name);
    }

    [Fact]
    public async Task A_tab_that_gets_an_editor_of_another_kind_gets_a_new_viewer_and_the_old_one_stops()
    {
        var (session, editor, _) = await CreateAsync();
        var hurt = IdOf(editor, "OnPlayerHurt");
        editor.OpenHookCommand.Execute(hurt);
        var old = ViewerOf(editor, "OnPlayerHurt")!;
        await WaitForReadyAsync(old);
        var simple = (SimpleHook)HookEdits.Find(session.Project, hurt)!.Value.Hook;
        var modify = EditorCorpus.Modify(simple.Name, simple.AssemblyName, simple.TypeName, simple.Signature) with { Id = hurt, InjectionIndex = 1, IndexBase = IndexBase.Original };

        session.Apply("convert", project => HookEdits.ReplaceHook(project, hurt, modify));

        Assert.IsType<ModifyHookEditorViewModel>(editor.Tabs.Single().Content);
        var fresh = ViewerOf(editor, "OnPlayerHurt")!;
        Assert.NotSame(old, fresh);
        await WaitForReadyAsync(fresh);

        var before = _assemblies.Lookups.Count;
        session.Apply("folder", project => project with { TargetDirectory = AnotherGameFolder() });
        Assert.Equal(1, _assemblies.Lookups.Count - before);
    }

    [Fact]
    public async Task Dispose_stops_the_viewers_of_the_open_tabs()
    {
        var (session, editor, _) = await CreateAsync();
        editor.OpenHookCommand.Execute(IdOf(editor, "OnPlayerHurt"));
        await WaitForReadyAsync(ViewerOf(editor, "OnPlayerHurt")!);
        var before = _assemblies.Lookups.Count;

        editor.Dispose();
        session.Apply("folder", project => project with { TargetDirectory = AnotherGameFolder() });

        Assert.Equal(before, _assemblies.Lookups.Count);
    }

    [Fact]
    public async Task The_editor_needs_a_game_assembly_service()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ct: Token);

        Assert.Throws<ArgumentNullException>(() => new EditorViewModel(session, _dialogs, _picker, _windows, null!, new FakePatchRunner()));
    }
}
