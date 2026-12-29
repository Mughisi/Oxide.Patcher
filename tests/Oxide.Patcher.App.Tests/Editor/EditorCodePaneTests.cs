using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Mono.Cecil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// How the editor shell gives each hook tab its code pane (<see cref="HookEditorViewModel.OriginalCode"/>): the decompiled code and the original IL.
/// </summary>
public sealed class EditorCodePaneTests : IDisposable
{
    private const string _add = "Health += amount;";

    private const string _return = "return Health;";

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeFilePickerService _picker = new();
    private readonly FakeWindowService _windows = new();
    private readonly FakeGameAssemblyService _assemblies = new();
    private readonly FakeGameCodeService _code = new();
    private readonly GameCodeService _real = new();
    private readonly List<IDisposable> _disposables = [];

    public EditorCodePaneTests() => _code.OnDecompileAsync = _real.DecompileAsync;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The entry of "return Health;" in Player.Heal is not instruction 0, which belongs to "Health += amount;".
    private static SimpleHook HealHook { get; } = CorpusGame.Simple("OnHeal", CorpusGame.Heal, 7) with { IndexBase = IndexBase.Original };

    private static ModifyHook UpdateHook { get; } = EditorCorpus.Modify("OnUpdate", CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Update) with
    {
        InjectionIndex = 0,
        IndexBase = IndexBase.Original,
    };

    private static InitOxideHook InitHook { get; } = EditorCorpus.InitOxide("InitOxide", CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Update) with
    {
        InjectionIndex = 0,
        IndexBase = IndexBase.Original,
    };

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        _real.Dispose();
        _temp.Dispose();
    }

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    /// <summary>
    /// A game on disk, and the fake assembly service that finds its methods.
    /// </summary>
    private string WriteGame()
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        var assembly = AssemblyDefinition.ReadAssembly(Path.Combine(folder, CorpusGame.AssemblyFile));
        _disposables.Add(assembly);
        var type = assembly.MainModule.GetType(CorpusGame.TypeName);
        _assemblies.OnFind = (_, hook) => type.Methods.Single(method => method.Name == hook.Signature.Name);

        return folder;
    }

    private async Task<ProjectSession> OpenSessionAsync(string gameFolder)
    {
        var project = new Project("Code", gameFolder, null,
        [
            new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [HealHook, UpdateHook, InitHook], [], [])]),
        ]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "project", Token);
        if (session.Project.TargetDirectory != gameFolder)
        {
            session.Apply("game folder", p => p with { TargetDirectory = gameFolder });
        }

        return session;
    }

    private async Task<(ProjectSession Session, EditorViewModel Editor, string GameFolder)> CreateAsync()
    {
        var folder = WriteGame();
        var session = await OpenSessionAsync(folder);
        var editor = new EditorViewModel(session, _dialogs, _picker, _windows, _assemblies, new FakePatchRunner(), code: _code);
        _disposables.Add(editor);

        return (session, editor, folder);
    }

    private static HookEditorViewModel EditorOf(EditorViewModel editor, HookId id) =>
        Assert.IsAssignableFrom<HookEditorViewModel>(editor.Tabs.Single(tab => tab.HookId == id).Content);

    private static MethodCodeViewModel Open(EditorViewModel editor, HookId id)
    {
        editor.OpenHookCommand.Execute(id);
        var pane = EditorOf(editor, id).OriginalCode;
        Assert.NotNull(pane);

        return pane;
    }

    private static int LineOf(MethodCodeViewModel pane, string text)
    {
        var line = Array.FindIndex(pane.Text.Split('\n'), l => l.Contains(text, StringComparison.Ordinal));
        Assert.True(line >= 0, $"'{text}' is not in:\n{pane.Text}");

        return line + 1;
    }

    private static async Task WaitForReadyAsync(MethodCodeViewModel pane)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool Ready() => pane.State == CodeViewState.Ready && pane.Il.State == MethodListingState.Ready;
        void Check(object? sender, PropertyChangedEventArgs e)
        {
            if (Ready())
            {
                done.TrySetResult();
            }
        }

        pane.PropertyChanged += Check;
        pane.Il.PropertyChanged += Check;
        try
        {
            if (!Ready())
            {
                await done.Task.WaitAsync(_timeout, Token);
            }
        }
        finally
        {
            pane.PropertyChanged -= Check;
            pane.Il.PropertyChanged -= Check;
        }
    }

    // ------------------------------------------------------------------------------------------------------------------------ tests

    [Fact]
    public Task Simple_and_Modify_editors_have_a_code_pane_that_loads_when_the_tab_opens() => UiThread.RunAsync(async () =>
    {
        var (_, editor, folder) = await CreateAsync();
        Assert.Empty(_code.Decompilations);
        Assert.Empty(_assemblies.Lookups);

        var simple = Open(editor, HealHook.Id);

        Assert.Same(simple.Il, EditorOf(editor, HealHook.Id).OriginalIl);
        await WaitForReadyAsync(simple);
        Assert.Equal(LineOf(simple, _return), simple.InjectionLine);
        Assert.Equal(7, simple.Il.InjectionIndex);
        Assert.Equal((folder, CorpusGame.Heal), (_code.Decompilations.Single().GameFolder, _code.Decompilations.Single().Key.Signature));

        var modify = Open(editor, UpdateHook.Id);

        Assert.NotSame(simple, modify);
        Assert.Same(modify.Il, EditorOf(editor, UpdateHook.Id).OriginalIl);
        await WaitForReadyAsync(modify);
        Assert.Equal(CorpusGame.Update, modify.Key!.Value.Signature);
        Assert.NotNull(modify.InjectionLine);
        Assert.Equal(2, _code.Decompilations.Count);
        Assert.Equal(2, _assemblies.Lookups.Count);

        // Coming back to a tab that is open loads nothing.
        Assert.Same(simple, Open(editor, HealHook.Id));
        Assert.Equal(2, _code.Decompilations.Count);
        Assert.Equal(2, _assemblies.Lookups.Count);
    });

    [Fact]
    public Task The_initialize_oxide_editor_has_a_code_pane_too() => UiThread.RunAsync(async () =>
    {
        var (_, editor, _) = await CreateAsync();

        var pane = Open(editor, InitHook.Id);

        Assert.IsType<InitOxideHookViewModel>(editor.SelectedTab!.Content);
        Assert.Same(pane.Il, EditorOf(editor, InitHook.Id).OriginalIl);
        await WaitForReadyAsync(pane);
        Assert.Equal(CorpusGame.Update, pane.Key!.Value.Signature);
        Assert.NotNull(pane.InjectionLine);
        Assert.Equal(0, pane.Il.InjectionIndex);
        Assert.Single(_code.Decompilations);
    });

    [Fact]
    public Task Closing_the_tab_disposes_the_code_pane() => UiThread.RunAsync(async () =>
    {
        var (session, editor, folder) = await CreateAsync();
        var closed = Open(editor, HealHook.Id);
        var kept = Open(editor, UpdateHook.Id);
        await WaitForReadyAsync(closed);
        await WaitForReadyAsync(kept);
        Assert.Equal(2, _code.ListenerCount);
        var line = closed.InjectionLine;

        await editor.CloseTabCommand.ExecuteAsync(editor.Tabs.Single(tab => tab.HookId == HealHook.Id));

        Assert.Equal(1, _code.ListenerCount);
        var decompilations = _code.Decompilations.Count;
        var lookups = _assemblies.Lookups.Count;

        // The closed pane follows neither the project nor the game files, and its IL viewer does not either.
        session.Apply("index", project => HookEdits.UpdateSimple(project, HealHook.Id, hook => hook with { InjectionIndex = 0 }));
        _code.Invalidate(folder);
        await WaitForReadyAsync(kept);

        Assert.Equal(line, closed.InjectionLine);
        Assert.Equal(decompilations + 1, _code.Decompilations.Count);
        Assert.Equal(CorpusGame.Update, _code.Decompilations[^1].Key.Signature);
        Assert.Equal(lookups + 1, _assemblies.Lookups.Count);
        Assert.Equal(UpdateHook.Id, _assemblies.Lookups[^1].Hook.Id);

        var elsewhere = _temp.Combine("elsewhere");
        Directory.CreateDirectory(elsewhere);
        lookups = _assemblies.Lookups.Count;
        session.Apply("folder", project => project with { TargetDirectory = elsewhere });

        Assert.Equal(lookups + 1, _assemblies.Lookups.Count);
        Assert.Equal(UpdateHook.Id, _assemblies.Lookups[^1].Hook.Id);

        editor.Dispose();

        Assert.Equal(0, _code.ListenerCount);
    });

    [Fact]
    public Task Editing_the_injection_index_in_the_editor_moves_the_injection_line_without_decompiling_again() => UiThread.RunAsync(async () =>
    {
        var (_, editor, _) = await CreateAsync();
        var pane = Open(editor, HealHook.Id);
        await WaitForReadyAsync(pane);
        var hook = Assert.IsType<SimpleHookEditorViewModel>(editor.SelectedTab!.Content);
        var text = pane.Text;

        // The first instruction of the other statement.
        pane.SelectLineCommand.Execute(LineOf(pane, _add));
        var index = pane.HighlightedIlIndexes!.Value.From;

        hook.InjectionIndex = index;
        Assert.True(hook.Commit());

        Assert.Same(pane, hook.OriginalCode);
        Assert.Equal(LineOf(pane, _add), pane.InjectionLine);
        Assert.Equal(index, pane.Il.InjectionIndex);
        Assert.Equal(CodeViewState.Ready, pane.State);
        Assert.Same(text, pane.Text);
        Assert.Single(_code.Decompilations);
        Assert.Single(_assemblies.Lookups);

        editor.UndoCommand.Execute(null);

        Assert.Equal(LineOf(pane, _return), pane.InjectionLine);
        Assert.Single(_code.Decompilations);
    });

    [Fact]
    public Task Converting_a_hook_keeps_one_code_pane_for_the_new_editor_and_disposes_the_old() => UiThread.RunAsync(async () =>
    {
        var (_, editor, folder) = await CreateAsync();
        var old = Open(editor, HealHook.Id);
        await WaitForReadyAsync(old);
        var oldLine = old.InjectionLine;

        await EditorOf(editor, HealHook.Id).ConvertCommand.ExecuteAsync(null);

        var converted = Assert.IsType<ModifyHookEditorViewModel>(editor.Tabs.Single().Content);
        var pane = converted.OriginalCode;
        Assert.NotNull(pane);
        Assert.NotSame(old, pane);
        Assert.Same(pane.Il, converted.OriginalIl);
        Assert.Equal(1, _code.ListenerCount);
        await WaitForReadyAsync(pane);
        Assert.Equal(oldLine, pane.InjectionLine);

        var decompilations = _code.Decompilations.Count;
        var lookups = _assemblies.Lookups.Count;
        _code.Invalidate(folder);
        await WaitForReadyAsync(pane);

        Assert.Equal(decompilations + 1, _code.Decompilations.Count);
        Assert.Equal(lookups + 1, _assemblies.Lookups.Count);

        editor.UndoCommand.Execute(null);

        var back = Assert.IsType<SimpleHookEditorViewModel>(editor.Tabs.Single().Content).OriginalCode;
        Assert.NotNull(back);
        Assert.NotSame(pane, back);
        Assert.Equal(1, _code.ListenerCount);
        await WaitForReadyAsync(back);
    });

    [Fact]
    public Task Forgetting_the_game_files_reloads_the_code_and_the_IL_of_an_open_hook_tab() => UiThread.RunAsync(async () =>
    {
        var (_, editor, folder) = await CreateAsync();
        var pane = Open(editor, HealHook.Id);
        await WaitForReadyAsync(pane);

        // A patch run that wrote into the game folder tells the services, the code service last.
        _code.Invalidate(folder);
        await WaitForReadyAsync(pane);

        Assert.Equal(2, _code.Decompilations.Count);
        Assert.Equal(2, _assemblies.Lookups.Count);
        Assert.Equal(7, pane.Il.InjectionIndex);
        Assert.Equal(LineOf(pane, _return), pane.InjectionLine);

        // The Reload button of the IL viewer: the code is read again too.
        await pane.Il.ReloadCommand.ExecuteAsync(null);
        await WaitForReadyAsync(pane);

        Assert.Equal(3, _code.Decompilations.Count);
        Assert.Equal(7, pane.Il.InjectionIndex);
        Assert.Equal(LineOf(pane, _return), pane.InjectionLine);
    });

    [Fact]
    public Task Without_a_code_service_a_hook_tab_has_no_code_pane_and_still_lists_the_IL() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var session = await OpenSessionAsync(folder);
        using var editor = new EditorViewModel(session, _dialogs, _picker, _windows, _assemblies, new FakePatchRunner());

        editor.OpenHookCommand.Execute(HealHook.Id);

        var hook = EditorOf(editor, HealHook.Id);
        Assert.Null(hook.OriginalCode);
        Assert.NotNull(hook.OriginalIl);
    });

    [Fact]
    public Task The_editor_of_the_factory_gives_hook_tabs_a_code_pane() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var services = new ServiceCollection();
        services.AddSingleton<IAppPaths>(new FakeAppPaths(_temp.Path));
        services.AddSingleton<IDialogService>(_dialogs);
        services.AddSingleton<IFilePickerService>(_picker);
        services.AddSingleton<IWindowService>(_windows);
        services.AddSingleton<IGameAssemblyService>(_assemblies);
        services.AddSingleton<IGameCodeService>(_code);
        services.AddSingleton<IPatchRunner>(new FakePatchRunner());
        services.AddSingleton<IUpdateCheckService>(new FakeUpdateCheckService());
        services.AddSingleton<IDocsRunner>(new FakeDocsRunner());
        services.AddPatcherApp();
        using var provider = services.BuildServiceProvider();
        var session = await OpenSessionAsync(folder);
        using var editor = provider.GetRequiredService<IEditorViewModelFactory>().Create(session);

        var pane = Open(editor, HealHook.Id);
        await WaitForReadyAsync(pane);

        Assert.Single(_code.Decompilations);
    });
}
