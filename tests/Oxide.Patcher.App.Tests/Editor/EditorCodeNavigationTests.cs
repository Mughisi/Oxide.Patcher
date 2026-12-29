using Microsoft.Extensions.Logging.Abstractions;
using Mono.Cecil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Serialization.Projects;
using Oxide.Patcher.Verification.Review;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// Making a hook from the code of a method, and going to a hook.
/// </summary>
public sealed class EditorCodeNavigationTests
{
    private const string _busy = "A save is in progress.";

    private const string _return = "return Health;";

    private static MethodKey Heal => NavigationRig.Heal;

    private static async Task<HookDefinition> HookAsync(NavigationRig rig, MethodKey key, int? index)
    {
        var before = rig.Hooks().Select(static hook => hook.Id).ToHashSet();
        await rig.Editor.HookThisMethodCommand.ExecuteAsync(new HookRequestedEventArgs(key, index));

        return Assert.Single(rig.Hooks(), hook => !before.Contains(hook.Id));
    }

    /// <summary>
    /// Selects a line in the view and asks for a hook there, as the view does; returns the new hook.
    /// </summary>
    private static async Task<SimpleHook> HookHereAsync(NavigationRig rig, MethodCodeViewModel pane, string text)
    {
        var before = rig.Hooks().Select(static hook => hook.Id).ToHashSet();
        pane.SelectLineCommand.Execute(NavigationRig.LineOf(pane, text));
        pane.HookHereCommand.Execute(null);
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;

        return Assert.IsType<SimpleHook>(Assert.Single(rig.Hooks(), hook => !before.Contains(hook.Id)));
    }

    private static string HashOf(string gameFolder, MethodKey key)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(Path.Combine(gameFolder, key.AssemblyName));

        return MethodHasher.Hash(new AssemblyIndex(assembly).FindMethod(key.TypeName, key.Signature)!);
    }

    [Fact]
    public Task HookThisMethod_opens_the_hook_tab_and_is_one_undo_step() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync(healOff: true);
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);
        var before = rig.Session.Project;
        var descriptions = new List<string>();
        rig.Session.Changed += (_, change) => descriptions.Add(change.Description);

        var hook = Assert.IsType<SimpleHook>(await HookAsync(rig, Heal, null));

        Assert.Equal(["Hook Heal"], descriptions);
        Assert.Equal("OnHeal", hook.HookName);
        Assert.Equal(Heal, MethodKey.Of(hook));
        Assert.Equal(0, hook.InjectionIndex);
        Assert.Equal(IndexBase.Original, hook.IndexBase);
        Assert.Equal(HashOf(rig.GameFolder, Heal), hook.MsilHash);
        Assert.Equal(hook.Id, rig.Editor.SelectedTab!.HookId);
        Assert.Equal("OnHeal", rig.Editor.SelectedTab.Title);
        var editor = Assert.IsType<SimpleHookEditorViewModel>(rig.Editor.SelectedTab.Content);
        await NavigationRig.WaitForReadyAsync(editor.OriginalCode!);
        Assert.NotNull(editor.OriginalCode!.InjectionLine);

        // The open view of the method follows the project: the new hook is marked there.
        Assert.Contains(view.Markers, marker => marker.HookId == hook.Id);

        rig.Editor.UndoCommand.Execute(null);

        Assert.Equal(before, rig.Session.Project);
        Assert.Equal(TabId.ForMethod(Heal), Assert.Single(rig.Editor.Tabs).Id);
        Assert.DoesNotContain(view.Markers, marker => marker.HookId == hook.Id);
    });

    [Fact]
    public Task Hook_method_asks_for_the_start_of_the_method_whatever_is_selected() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var view = rig.OpenMethod(Heal);
        Assert.False(view.HookMethodCommand.CanExecute(null));
        await NavigationRig.WaitForReadyAsync(view);
        view.SelectLineCommand.Execute(NavigationRig.LineOf(view, _return));
        var before = rig.Hooks().Select(static hook => hook.Id).ToHashSet();

        Assert.True(view.HookMethodCommand.CanExecute(null));
        view.HookMethodCommand.Execute(null);
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;

        var hook = Assert.IsType<SimpleHook>(Assert.Single(rig.Hooks(), hook => !before.Contains(hook.Id)));
        Assert.Equal(0, hook.InjectionIndex);
    });

    [Fact]
    public Task Hook_at_the_selection_needs_a_selected_line() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync(healOff: true);
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);
        var changes = 0;
        view.HookAtSelectionCommand.CanExecuteChanged += (_, _) => changes++;
        Assert.False(view.HookAtSelectionCommand.CanExecute(null));

        view.SelectLineCommand.Execute(NavigationRig.LineOf(view, _return));
        var expected = view.HighlightedIlIndexes!.Value.From;

        Assert.True(changes > 0);
        Assert.True(view.HookAtSelectionCommand.CanExecute(null));
        var before = rig.Hooks().Select(static hook => hook.Id).ToHashSet();
        view.HookAtSelectionCommand.Execute(null);
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;
        var hook = Assert.IsType<SimpleHook>(Assert.Single(rig.Hooks(), hook => !before.Contains(hook.Id)));
        Assert.Equal(expected, hook.InjectionIndex);
    });

    [Fact]
    public Task Hook_at_a_line_selects_it_and_asks_for_a_hook_there() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync(healOff: true);
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);
        var line = NavigationRig.LineOf(view, _return);
        List<int?> asked = [];
        view.HookRequested += (_, e) => asked.Add(e.Row);

        view.HookAtLineCommand.Execute(line);

        Assert.Equal(line, view.SelectedLine);
        Assert.Equal(view.HighlightedIlIndexes!.Value.From, Assert.Single(asked));
    });

    [Fact]
    public Task Hook_at_a_line_without_a_place_asks_for_nothing() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);
        List<int?> asked = [];
        view.HookRequested += (_, e) => asked.Add(e.Row);

        // A line the text does not have selects nothing: that must not become a hook at the start of the method. The declaration has no statement.
        view.HookAtLineCommand.Execute(0);
        view.HookAtLineCommand.Execute(10_000);
        view.HookAtLineCommand.Execute(1);

        Assert.Empty(asked);
        Assert.Equal(1, view.SelectedLine);
        Assert.NotNull(view.HookHereNote);
    });

    [Fact]
    public Task A_method_view_counts_the_hooks_on_its_method() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);

        Assert.Equal(1, view.HookCount);

        // It follows the project.
        var added = await HookAsync(rig, Heal, null);
        Assert.Equal(2, view.HookCount);
        rig.Editor.UndoCommand.Execute(null);
        Assert.Equal(1, view.HookCount);
        Assert.DoesNotContain(rig.Hooks(), hook => hook.Id == added.Id);
    });

    [Fact]
    public Task A_method_without_hooks_counts_none() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        Assert.True(rig.Editor.ApplyEdit("Move", project => HookEdits.UpdateSimple(project, NavigationRig.HealHook.Id, hook => hook with { TypeName = "Game.Elsewhere" })));
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);

        Assert.Equal(0, view.HookCount);
    });

    [Fact]
    public Task ShowHookCode_opens_the_method_tab_of_the_hook() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        Assert.False(rig.Editor.ShowHookCodeCommand.CanExecute(null));
        Assert.False(rig.Editor.ShowHookCodeCommand.CanExecute(new HookId("nothing")));
        Assert.True(rig.Editor.ShowHookCodeCommand.CanExecute(NavigationRig.HealHook.Id));

        rig.Editor.ShowHookCodeCommand.Execute(NavigationRig.HealHook.Id);

        Assert.Equal(TabId.ForMethod(Heal), rig.Editor.SelectedTab!.Id);
    });

    [Fact]
    public Task A_hook_that_names_no_method_has_no_code_to_show() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        Assert.True(rig.Editor.ApplyEdit("Blank", project => HookEdits.UpdateSimple(project, NavigationRig.HealHook.Id, hook => hook with { TypeName = string.Empty })));

        Assert.False(rig.Editor.ShowHookCodeCommand.CanExecute(NavigationRig.HealHook.Id));
    });

    [Fact]
    public Task HookThisMethod_with_an_instruction_index_uses_it_as_the_Original_index() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync(healOff: true);

        var hook = Assert.IsType<SimpleHook>(await HookAsync(rig, Heal, 6));

        Assert.Equal(6, hook.InjectionIndex);
        Assert.Equal(IndexBase.Original, hook.IndexBase);
    });

    [Fact]
    public Task HookThisMethod_takes_the_signature_of_the_method_of_the_game() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync(healOff: true);

        // The key of a hook can carry a return type from an older build of the game.
        var stale = Heal with { Signature = Heal.Signature with { ReturnType = "System.Void" } };
        var hook = await HookAsync(rig, stale, 0);

        Assert.Equal(Heal.Signature, hook.Signature);
    });

    [Fact]
    public Task Hook_here_on_a_method_tab_makes_the_hook_at_the_selected_statement() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync(healOff: true);
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);
        view.SelectLineCommand.Execute(NavigationRig.LineOf(view, _return));
        var expected = view.HighlightedIlIndexes!.Value.From;
        Assert.NotEqual(0, expected);

        var hook = await HookHereAsync(rig, view, _return);

        Assert.Equal(expected, hook.InjectionIndex);
        Assert.Equal(hook.Id, rig.Editor.SelectedTab!.HookId);
    });

    [Fact]
    public Task Hook_here_on_the_code_of_a_hook_tab_moves_the_hook() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync(healOff: true);
        rig.Editor.OpenHookCommand.Execute(NavigationRig.HealHook.Id);
        var pane = Assert.IsType<SimpleHookEditorViewModel>(rig.Editor.SelectedTab!.Content).OriginalCode!;
        await NavigationRig.WaitForReadyAsync(pane);

        var count = rig.Hooks().Count;
        pane.SelectLineCommand.Execute(NavigationRig.LineOf(pane, _return));
        Assert.False(pane.HookHereCommand.CanExecute(null));

        pane.HookAtSelectionCommand.Execute(null);
        await pane.PickCommand.ExecutionTask!;

        var hook = Assert.IsType<SimpleHook>(rig.Hooks().Single(static hook => hook.Id == NavigationRig.HealHook.Id));
        Assert.Equal(pane.HighlightedIlIndexes!.Value.From, hook.InjectionIndex);
        Assert.Equal(count, rig.Hooks().Count);
        Assert.Null(rig.Editor.HookThisMethodCommand.ExecutionTask);
    });

    [Fact]
    public Task Only_the_views_that_are_open_ask_for_hooks() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync(healOff: true);
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);
        rig.Editor.OpenHookCommand.Execute(NavigationRig.HealHook.Id);
        var old = Assert.IsType<SimpleHookEditorViewModel>(rig.Editor.SelectedTab!.Content);
        await NavigationRig.WaitForReadyAsync(old.OriginalCode!);

        // A conversion replaces the editor and its code view: the new one is connected, the old one is not.
        await old.ConvertCommand.ExecuteAsync(null);
        var converted = Assert.IsType<ModifyHookEditorViewModel>(rig.Editor.SelectedTab!.Content).OriginalCode!;
        await NavigationRig.WaitForReadyAsync(converted);
        var count = rig.Hooks().Count;

        var project = rig.Session.Project;
        old.OriginalCode!.HookAtLineCommand.Execute(NavigationRig.LineOf(converted, _return));

        Assert.Same(project, rig.Session.Project);
        converted.HookAtLineCommand.Execute(NavigationRig.LineOf(converted, _return));
        await converted.PickCommand.ExecutionTask!;
        Assert.NotSame(project, rig.Session.Project);
        Assert.Null(rig.Editor.HookThisMethodCommand.ExecutionTask);
        Assert.Equal(count, rig.Hooks().Count);

        await rig.Editor.CloseTabCommand.ExecuteAsync(rig.Editor.Tabs.Single(tab => tab.Id == TabId.ForMethod(Heal)));
        var asked = rig.Editor.HookThisMethodCommand.ExecutionTask;
        count = rig.Hooks().Count;

        view.HookHereCommand.Execute(null);

        Assert.Same(asked, rig.Editor.HookThisMethodCommand.ExecutionTask);
        Assert.Equal(count, rig.Hooks().Count);
    });

    [Fact]
    public Task A_second_request_while_the_first_is_looking_up_the_method_makes_no_second_hook() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);
        var find = rig.Assemblies.OnFindAsync!;
        var gate = new TaskCompletionSource();
        rig.Assemblies.OnFindAsync = async (folder, hook, token) =>
        {
            await gate.Task;

            return await find(folder, hook, token);
        };
        var count = rig.Hooks().Count;

        view.HookHereCommand.Execute(null);
        view.HookHereCommand.Execute(null);
        gate.SetResult();
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;

        Assert.Equal(count + 1, rig.Hooks().Count);
    });

    [Fact]
    public Task HookThisMethod_while_a_save_runs_shows_the_busy_message_and_creates_nothing() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var count = rig.Hooks().Count;
        var gate = new TaskCompletionSource();
        rig.Picker.SaveGate = gate.Task;
        var saving = rig.Editor.SaveAsCommand.ExecuteAsync(null);

        await rig.Editor.HookThisMethodCommand.ExecuteAsync(new HookRequestedEventArgs(Heal, null));

        Assert.Equal(_busy, rig.Editor.Error);
        Assert.Equal(count, rig.Hooks().Count);
        Assert.Empty(rig.Editor.Tabs);
        Assert.Empty(rig.Assemblies.Lookups);
        gate.SetResult();
        await saving;
    });

    [Fact]
    public Task A_save_that_starts_during_the_lookup_refuses_the_hook() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var find = rig.Assemblies.OnFindAsync!;
        var lookup = new TaskCompletionSource();
        rig.Assemblies.OnFindAsync = async (folder, hook, token) =>
        {
            await lookup.Task;

            return await find(folder, hook, token);
        };
        var count = rig.Hooks().Count;
        var hooking = rig.Editor.HookThisMethodCommand.ExecuteAsync(new HookRequestedEventArgs(Heal, null));
        var picker = new TaskCompletionSource();
        rig.Picker.SaveGate = picker.Task;
        var saving = rig.Editor.SaveAsCommand.ExecuteAsync(null);

        lookup.SetResult();
        await hooking;

        Assert.Equal(_busy, rig.Editor.Error);
        Assert.Equal(count, rig.Hooks().Count);
        Assert.Empty(rig.Editor.Tabs);
        picker.SetResult();
        await saving;
    });

    [Theory]
    [InlineData("folder")]
    [InlineData("dispose")]
    public Task A_lookup_that_is_overtaken_makes_no_hook(string what) => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var find = rig.Assemblies.OnFindAsync!;
        var lookup = new TaskCompletionSource();
        rig.Assemblies.OnFindAsync = async (folder, hook, token) =>
        {
            await lookup.Task;

            return await find(folder, hook, token);
        };
        var count = rig.Hooks().Count;
        var hooking = rig.Editor.HookThisMethodCommand.ExecuteAsync(new HookRequestedEventArgs(Heal, null));
        if (what == "folder")
        {
            rig.Session.Apply("folder", project => project with { TargetDirectory = rig.Temp.Combine("elsewhere") });
        }
        else
        {
            rig.Editor.Dispose();
        }

        lookup.SetResult();
        await hooking;

        Assert.Equal(count, rig.Hooks().Count);
        Assert.Empty(rig.Editor.Tabs);
        Assert.Equal(what == "folder", rig.Editor.Error is not null);
    });

    [Theory]
    [InlineData("Missing", "no method")]
    [InlineData("Index", "no instruction 500")]
    [InlineData("Folder", "game folder")]
    public Task HookThisMethod_that_cannot_be_made_says_why_and_creates_nothing(string what, string expected) => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var key = what == "Missing" ? Heal with { Signature = Heal.Signature with { Name = "Vanished" } } : Heal;
        if (what == "Folder")
        {
            rig.Session.Apply("folder", project => project with { TargetDirectory = string.Empty });
        }

        var before = rig.Session.Project;

        await rig.Editor.HookThisMethodCommand.ExecuteAsync(new HookRequestedEventArgs(key, what == "Index" ? 500 : null));

        Assert.Contains(expected, rig.Editor.Error, StringComparison.Ordinal);
        Assert.Equal(before, rig.Session.Project);
        Assert.Empty(rig.Editor.Tabs);
    });

    [Fact]
    public Task GoToHook_opens_or_focuses_the_tab_of_the_hook() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();

        rig.Editor.GoToHookCommand.Execute(NavigationRig.HealHook.Id);
        _ = rig.OpenMethod(Heal);
        rig.Editor.GoToHookCommand.Execute(NavigationRig.HealHook.Id);

        Assert.Equal(2, rig.Editor.Tabs.Count);
        Assert.Equal(NavigationRig.HealHook.Id, rig.Editor.SelectedTab!.HookId);
    });

    [Fact]
    public Task Opening_a_hook_from_the_code_of_a_tab_brings_its_tab() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var view = rig.OpenMethod(Heal);

        view.OpenHookCommand.Execute(NavigationRig.HealHook.Id);
        var pane = ((HookEditorViewModel)rig.Editor.SelectedTab!.Content!).OriginalCode!;
        rig.Editor.SelectedTab = rig.Editor.Tabs[0];
        pane.OpenHookCommand.Execute(NavigationRig.HealHook.Id);

        Assert.Equal(2, rig.Editor.Tabs.Count);
        Assert.Equal(NavigationRig.HealHook.Id, rig.Editor.SelectedTab!.HookId);
    });

    [Fact]
    public Task A_hook_made_from_the_code_patches_cleanly_on_the_test_game() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync(healOff: true);
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);
        _ = await HookHereAsync(rig, view, _return);
        using var editor = new EditorViewModel(
            rig.Session, rig.Dialogs, rig.Picker, new FakeWindowService(), rig.Assemblies, new PatchRunner(NullLogger<PatchEngine>.Instance));

        Assert.True(editor.Session.Project.VerifyWhenPatching);
        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
        Assert.Null(editor.PatchRun.ErrorMessage);
        Assert.Empty(editor.PatchRun.FailedHooks);
        Assert.Equal(0, editor.PatchRun.Problems);
    });

    [Fact]
    public Task Hooks_made_this_way_patch_cleanly() => UiThread.RunAsync(async () =>
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var coreFile = Path.Combine(Variable("OXIDE_TEST_RUST_PATCHED"), "Oxide.Core.dll");
        Assert.SkipUnless(Directory.Exists(managed), managed + " does not exist");
        Assert.SkipUnless(File.Exists(coreFile), coreFile + " does not exist");

        // The real folder is only read: the hook is made and patched against a temp copy.
        using var temp = new TempDirectory();
        var game = temp.Combine("game");
        Directory.CreateDirectory(game);
        foreach (var file in Directory.EnumerateFiles(managed))
        {
            File.Copy(file, Path.Combine(game, Path.GetFileName(file)));
        }

        Directory.CreateDirectory(Path.Combine(game, "lib"));
        File.Copy(coreFile, Path.Combine(game, "lib", "Oxide.Core.dll"));
        MethodKey key;
        using (var assembly = AssemblyDefinition.ReadAssembly(Path.Combine(game, EditorCorpus.Main)))
        {
            var method = assembly.MainModule.GetType("PowerCounter").Methods.Single(static m => m.Name == "ToggleDisplayMode");
            key = new MethodKey(EditorCorpus.Main, "PowerCounter", MethodSignatures.Of(method));
        }

        var project = new Project("Rust", game, Path.Combine("lib", "Oxide.Core.dll"), [new Layer("base", LayerRole.Base, false, null, [])]);
        var path = temp.Combine("project", "rust.opproj");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await ProjectFile.SaveAsync(path, project, CancellationToken.None);
        var session = await ProjectSession.OpenAsync(path, CancellationToken.None);
        using var assemblies = new GameAssemblyService();
        using var code = new GameCodeService();
        using var editor = new EditorViewModel(
            session, new FakeDialogService(), new FakeFilePickerService(), new FakeWindowService(), assemblies, new PatchRunner(NullLogger<PatchEngine>.Instance), code: code);
        editor.OpenMethodCommand.Execute(key);
        var view = Assert.IsType<MethodCodeViewModel>(editor.SelectedTab!.Content);
        await NavigationRig.WaitForReadyAsync(view);

        view.HookHereCommand.Execute(null);
        await editor.HookThisMethodCommand.ExecutionTask!;

        Assert.Null(editor.Error);
        var hook = Assert.IsType<SimpleHook>(Assert.Single(session.Resolved.Manifests.SelectMany(static manifest => manifest.Hooks)).Hook);
        Assert.Equal(key, MethodKey.Of(hook));
        Assert.Equal("OnToggleDisplayMode", hook.Name);
        Assert.NotEmpty(hook.MsilHash);
        Assert.True(editor.Session.Project.VerifyWhenPatching);

        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
        Assert.Null(editor.PatchRun.ErrorMessage);
        Assert.Empty(editor.PatchRun.FailedHooks);
        Assert.Equal(0, editor.PatchRun.Problems);
    });

    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }
}
