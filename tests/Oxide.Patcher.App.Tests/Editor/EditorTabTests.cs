using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The tabs of the editor: hooks, methods and types each in their own, told apart by <see cref="TabId"/>.
/// </summary>
public sealed class EditorTabTests
{
    private const string _closeTitle = "Close hook editor";

    private static MethodKey Heal => NavigationRig.Heal;

    [Fact]
    public void A_tab_id_tells_the_kinds_apart_and_only_a_hook_tab_has_a_hook_id()
    {
        var hook = new EditorTab(TabId.ForHook(NavigationRig.HealHook.Id), "t", null);
        var method = new EditorTab(TabId.ForMethod(Heal), "t", null);
        var type = new EditorTab(TabId.ForType(CorpusGame.AssemblyFile, CorpusGame.TypeName), "t", null);

        Assert.Equal([TabKind.Hook, TabKind.Method, TabKind.Type], [hook.Id.Kind, method.Id.Kind, type.Id.Kind]);
        Assert.Equal(NavigationRig.HealHook.Id, hook.HookId);
        Assert.Null(method.HookId);
        Assert.Null(type.HookId);
    }

    [Fact]
    public void A_method_tab_id_is_the_method_whatever_instances_and_assembly_spelling_name_it()
    {
        var same = new MethodKey(CorpusGame.AssemblyFile.ToUpperInvariant(), CorpusGame.TypeName, Heal.Signature with { Parameters = ["System.Int32"] });

        Assert.Equal(TabId.ForMethod(Heal), TabId.ForMethod(same));
        Assert.Equal(TabId.ForType(CorpusGame.AssemblyFile, "A.B"), TabId.ForType(CorpusGame.AssemblyFile.ToLowerInvariant(), "A.B"));

        // An overload, another return type, another visibility, another type and another assembly are other methods.
        MethodKey[] others =
        [
            Heal with { Signature = Heal.Signature with { Parameters = ["System.Single"] } },
            Heal with { Signature = Heal.Signature with { Parameters = [] } },
            Heal with { Signature = Heal.Signature with { ReturnType = "System.Void" } },
            Heal with { Signature = Heal.Signature with { Exposure = MethodExposure.Private } },
            Heal with { TypeName = "Game.Other" },
            Heal with { AssemblyName = "Other.dll" },
        ];
        Assert.Equal(others.Length + 1, others.Select(TabId.ForMethod).Append(TabId.ForMethod(Heal)).Distinct().Count());
        Assert.NotEqual(TabId.ForType(CorpusGame.AssemblyFile, "A.B"), TabId.ForType(CorpusGame.AssemblyFile, "A/B"));
    }

    [Fact]
    public Task A_hook_tab_and_a_method_tab_for_the_same_method_are_different_tabs() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();

        rig.Editor.OpenHookCommand.Execute(NavigationRig.HealHook.Id);
        var method = rig.OpenMethod(Heal);

        Assert.Equal(2, rig.Editor.Tabs.Count);
        Assert.Equal(TabId.ForHook(NavigationRig.HealHook.Id), rig.Editor.Tabs[0].Id);
        Assert.Equal(TabId.ForMethod(Heal), rig.Editor.Tabs[1].Id);
        Assert.Equal("Player.Heal", rig.Editor.Tabs[1].Title);
        Assert.Same(rig.Editor.Tabs[1], rig.Editor.SelectedTab);
        await NavigationRig.WaitForReadyAsync(method);
        Assert.Equal(Heal, method.Key);
        Assert.Contains("Health += amount;", method.Text, StringComparison.Ordinal);
    });

    [Fact]
    public Task Opening_the_same_method_twice_focuses_one_tab() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var first = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(first);
        _ = rig.OpenMethod(NavigationRig.Update);
        var decompilations = rig.Code.Decompilations.Count;

        var again = rig.OpenMethod(Heal);

        Assert.Same(first, again);
        Assert.Equal(2, rig.Editor.Tabs.Count);
        Assert.Equal(TabId.ForMethod(Heal), rig.Editor.SelectedTab!.Id);
        Assert.Equal(decompilations, rig.Code.Decompilations.Count);
    });

    [Fact]
    public Task A_type_tab_opens_once_and_shows_the_type() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();

        rig.Editor.OpenTypeCommand.Execute((CorpusGame.AssemblyFile, CorpusGame.TypeName));
        var tab = rig.Editor.SelectedTab!;
        _ = rig.OpenMethod(Heal);
        rig.Editor.OpenTypeCommand.Execute((CorpusGame.AssemblyFile, CorpusGame.TypeName));

        Assert.Same(tab, rig.Editor.SelectedTab);
        Assert.Equal(2, rig.Editor.Tabs.Count);
        Assert.Equal(TabId.ForType(CorpusGame.AssemblyFile, CorpusGame.TypeName), tab.Id);
        Assert.Equal("Player", tab.Title);
        var content = Assert.IsType<TypeInfoViewModel>(tab.Content);
        Assert.Equal((CorpusGame.AssemblyFile, CorpusGame.TypeName), (content.Assembly, content.FullName));
    });

    [Fact]
    public Task A_project_change_keeps_method_and_type_tabs() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        rig.Editor.OpenHookCommand.Execute(NavigationRig.HealHook.Id);
        _ = rig.OpenMethod(Heal);
        rig.Editor.OpenTypeCommand.Execute((CorpusGame.AssemblyFile, CorpusGame.TypeName));
        var kept = rig.Editor.Tabs.Skip(1).ToArray();

        rig.Session.Apply("remove", EditorCorpus.Remove(NavigationRig.HealHook.Id));

        Assert.Equal(kept, rig.Editor.Tabs);
    });

    [Fact]
    public Task Closing_a_method_tab_disposes_its_code_view_model() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var pane = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(pane);
        Assert.Equal(1, rig.Code.ListenerCount);

        await rig.Editor.CloseTabCommand.ExecuteAsync(rig.Editor.SelectedTab);

        Assert.Empty(rig.Editor.Tabs);
        Assert.Null(rig.Editor.SelectedTab);
        Assert.Equal(0, rig.Code.ListenerCount);

        // Disposing the editor disposes the method tabs that are still open.
        _ = rig.OpenMethod(Heal);
        Assert.Equal(1, rig.Code.ListenerCount);
        rig.Editor.Dispose();
        Assert.Equal(0, rig.Code.ListenerCount);
        rig.Editor.OpenMethodCommand.Execute(NavigationRig.Update);
        rig.Editor.OpenTypeCommand.Execute((CorpusGame.AssemblyFile, CorpusGame.TypeName));
        Assert.Equal(0, rig.Code.ListenerCount);
        Assert.Single(rig.Editor.Tabs);
    });

    [Fact]
    public Task CloseOtherTabs_closes_all_but_one_asking_about_pending_hook_text_and_stops_when_the_user_declines() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        _ = rig.OpenMethod(Heal);
        rig.Editor.OpenHookCommand.Execute(NavigationRig.HealHook.Id);
        var pending = Assert.IsType<SimpleHookEditorViewModel>(rig.Editor.SelectedTab!.Content);
        pending.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
        pending.ArgumentString = "banana";
        Assert.True(pending.HasPendingEdits);
        rig.Editor.OpenHookCommand.Execute(NavigationRig.UpdateHook.Id);
        _ = rig.OpenMethod(NavigationRig.Update);
        var kept = rig.Editor.Tabs.Single(tab => tab.HookId == NavigationRig.UpdateHook.Id);
        rig.Dialogs.ConfirmAnswer = false;

        await rig.Editor.CloseOtherTabsCommand.ExecuteAsync(kept);

        var question = Assert.Single(rig.Dialogs.Confirmations);
        Assert.Equal(_closeTitle, question.Title);
        Assert.Contains("HealHook", question.Message, StringComparison.Ordinal);

        // The method tab before the declined one is closed; that one and what comes after it stay.
        Assert.Equal(
            [TabId.ForHook(NavigationRig.HealHook.Id), TabId.ForHook(NavigationRig.UpdateHook.Id), TabId.ForMethod(NavigationRig.Update)],
            rig.Editor.Tabs.Select(static tab => tab.Id));
        Assert.Equal(kept.Id, rig.Editor.SelectedTab!.Id);
        Assert.Equal("banana", pending.ArgumentString);

        rig.Dialogs.ConfirmAnswer = true;
        await rig.Editor.CloseOtherTabsCommand.ExecuteAsync(kept);

        Assert.Equal(2, rig.Dialogs.Confirmations.Count);
        Assert.Same(kept, Assert.Single(rig.Editor.Tabs));
        Assert.Same(kept, rig.Editor.SelectedTab);
        Assert.Equal(1, rig.Code.ListenerCount);
    });

    [Fact]
    public Task CloseOtherTabs_applies_the_pending_text_of_the_tabs_it_closes() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        rig.Editor.OpenHookCommand.Execute(NavigationRig.HealHook.Id);
        var pending = Assert.IsType<SimpleHookEditorViewModel>(rig.Editor.SelectedTab!.Content);
        pending.HookName = "Renamed";
        _ = rig.OpenMethod(Heal);
        var kept = rig.Editor.SelectedTab!;

        await rig.Editor.CloseOtherTabsCommand.ExecuteAsync(kept);

        Assert.Empty(rig.Dialogs.Confirmations);
        Assert.Same(kept, Assert.Single(rig.Editor.Tabs));
        Assert.Equal("Renamed", rig.Hooks().Single(hook => hook.Id == NavigationRig.HealHook.Id).HookName);
    });

    [Fact]
    public Task CloseOtherTabs_stops_at_a_tab_that_cannot_close_while_a_save_runs() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        rig.Editor.OpenHookCommand.Execute(NavigationRig.HealHook.Id);
        var pending = Assert.IsType<SimpleHookEditorViewModel>(rig.Editor.SelectedTab!.Content);
        rig.Editor.OpenHookCommand.Execute(NavigationRig.UpdateHook.Id);
        _ = rig.OpenMethod(Heal);
        var kept = rig.Editor.SelectedTab!;
        var gate = new TaskCompletionSource();
        rig.Picker.SaveGate = gate.Task;
        var saving = rig.Editor.SaveAsCommand.ExecuteAsync(null);
        pending.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
        pending.ArgumentString = "this";

        await rig.Editor.CloseOtherTabsCommand.ExecuteAsync(kept);

        Assert.Equal("A save is in progress.", rig.Editor.Error);
        Assert.Equal(3, rig.Editor.Tabs.Count);
        Assert.Empty(rig.Dialogs.Confirmations);
        gate.SetResult();
        await saving;
    });

    [Fact]
    public Task CloseOtherTabs_ignores_no_tab_and_a_tab_that_is_not_open() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        _ = rig.OpenMethod(Heal);

        await rig.Editor.CloseOtherTabsCommand.ExecuteAsync(null);
        await rig.Editor.CloseOtherTabsCommand.ExecuteAsync(new EditorTab(TabId.ForMethod(NavigationRig.Update), "Player.Update", null));

        Assert.Single(rig.Editor.Tabs);
    });

    [Fact]
    public Task Settings_open_as_one_tab_and_a_second_request_brings_it_forward() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var editor = rig.Editor;

        editor.OpenSettingsCommand.Execute(null);
        var settings = Assert.Single(editor.Tabs);
        Assert.Equal(TabId.Settings, settings.Id);
        Assert.Equal(TabKind.Settings, settings.Id.Kind);
        Assert.Equal("Project settings", settings.Title);
        Assert.Same(editor.Settings, settings.Content);
        Assert.Null(settings.HookId);
        Assert.Same(settings, editor.SelectedTab);

        _ = rig.OpenMethod(Heal);
        editor.OpenSettingsCommand.Execute(null);
        Assert.Equal(2, editor.Tabs.Count);
        Assert.Same(settings, editor.SelectedTab);

        // A change of the project leaves the tab where it is.
        Assert.True(editor.ApplyEdit("rename", project => project with { Name = "Renamed" }));
        Assert.Same(settings, editor.Tabs[0]);
    });

    [Fact]
    public Task The_settings_tab_closes_like_any_other_and_keeps_an_invalid_value_until_the_user_agrees() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var editor = rig.Editor;

        // What is typed and can be applied goes into the project when the tab closes.
        editor.OpenSettingsCommand.Execute(null);
        editor.Settings.Name = "Renamed";
        await editor.CloseTabCommand.ExecuteAsync(editor.SelectedTab);
        Assert.Empty(editor.Tabs);
        Assert.Equal("Renamed", rig.Session.Project.Name);
        Assert.Empty(rig.Dialogs.Confirmations);

        // A value that cannot be applied keeps the tab until the user agrees to lose it.
        editor.OpenSettingsCommand.Execute(null);
        editor.Settings.Name = string.Empty;
        rig.Dialogs.ConfirmAnswer = false;
        await editor.CloseTabCommand.ExecuteAsync(editor.SelectedTab);
        Assert.Equal(TabId.Settings, Assert.Single(editor.Tabs).Id);
        Assert.Equal(string.Empty, editor.Settings.Name);
        var question = Assert.Single(rig.Dialogs.Confirmations);
        Assert.Equal(("Close project settings", "Discard", "Keep editing"), (question.Title, question.Accept, question.Cancel));

        rig.Dialogs.ConfirmAnswer = true;
        await editor.CloseTabCommand.ExecuteAsync(editor.SelectedTab);
        Assert.Empty(editor.Tabs);
        Assert.Equal("Renamed", editor.Settings.Name);
        Assert.False(editor.Settings.HasPendingEdits);
        Assert.False(editor.Settings.HasErrors);

        // The settings are the project's, not the tab's: closed and opened again they still follow it.
        Assert.True(editor.ApplyEdit("rename", project => project with { Name = "Again" }));
        Assert.Equal("Again", editor.Settings.Name);
        editor.OpenSettingsCommand.Execute(null);
        Assert.Same(editor.Settings, editor.SelectedTab!.Content);
    });

    [Fact]
    public Task Closing_the_settings_tab_with_one_invalid_field_keeps_the_valid_typed_ones() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var editor = rig.Editor;
        var folder = rig.Session.Project.TargetDirectory;
        var core = rig.Session.Project.OxideCorePath;
        editor.OpenSettingsCommand.Execute(null);
        editor.Settings.Name = "Renamed";
        editor.Settings.GameFolder = folder + "-nowhere";

        // Keeping the tab changes nothing.
        rig.Dialogs.ConfirmAnswer = false;
        await editor.CloseTabCommand.ExecuteAsync(editor.SelectedTab);
        Assert.NotEqual("Renamed", rig.Session.Project.Name);
        Assert.Equal(folder + "-nowhere", editor.Settings.GameFolder);
        _ = Assert.Single(editor.Tabs);

        rig.Dialogs.ConfirmAnswer = true;
        await editor.CloseTabCommand.ExecuteAsync(editor.SelectedTab);

        Assert.Empty(editor.Tabs);
        Assert.Equal("Renamed", rig.Session.Project.Name);
        Assert.Equal(folder, rig.Session.Project.TargetDirectory);
        Assert.Equal(core, rig.Session.Project.OxideCorePath);
        Assert.Equal(folder, editor.Settings.GameFolder);
        Assert.False(editor.Settings.HasPendingEdits);

        // The other way round: the name is the bad one, and the folder that exists is kept.
        var other = Path.Combine(folder, "other");
        Directory.CreateDirectory(other);
        editor.OpenSettingsCommand.Execute(null);
        editor.Settings.Name = string.Empty;
        editor.Settings.GameFolder = other;
        await editor.CloseTabCommand.ExecuteAsync(editor.SelectedTab);

        Assert.Equal("Renamed", rig.Session.Project.Name);
        Assert.Equal(other, rig.Session.Project.TargetDirectory);
        Assert.Equal("Renamed", editor.Settings.Name);
    });

    [Fact]
    public Task The_breadcrumb_names_the_assembly_the_type_and_the_method_of_a_hook_tab() => UiThread.RunAsync(async () =>
    {
        using var temp = new TempDirectory();
        var session = await EditorCorpus.OpenAsync(temp, ct: TestContext.Current.CancellationToken);
        using var editor = new EditorViewModel(session, new FakeDialogService(), new FakeFilePickerService(), new FakeWindowService(), new FakeGameAssemblyService(), new FakePatchRunner());
        var changes = new List<string?>();
        editor.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.Empty(editor.Breadcrumb);

        editor.OpenHookCommand.Execute(EditorCorpus.PlayerHurt.Id);
        Assert.Equal(["Assembly-CSharp", "BasePlayer", "Hurt(Single, String)"], editor.Breadcrumb);
        Assert.Contains(nameof(EditorViewModel.Breadcrumb), changes);

        editor.OpenHookCommand.Execute(EditorCorpus.EntitySpawned.Id);
        Assert.Equal(["Rust.Global", "BaseNetworkable", "Spawn(List`1<String>, BasePlayer/Inner&)"], editor.Breadcrumb);

        editor.OpenSettingsCommand.Execute(null);
        Assert.Equal(["Project settings"], editor.Breadcrumb);

        await editor.CloseTabCommand.ExecuteAsync(editor.SelectedTab);
        Assert.Equal("Rust.Global", editor.Breadcrumb[0]);
    });

    [Fact]
    public Task The_breadcrumb_of_a_method_tab_and_of_a_type_tab_says_what_they_show() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var editor = rig.Editor;
        var assembly = Path.GetFileNameWithoutExtension(CorpusGame.AssemblyFile);

        // What a view that reads the breadcrumb when it is told of a change ends up with.
        IReadOnlyList<string> shown = [];
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EditorViewModel.Breadcrumb))
            {
                shown = editor.Breadcrumb;
            }
        };

        _ = rig.OpenMethod(Heal);
        Assert.Equal([assembly, "Player", "Heal(Int32)"], shown);

        editor.OpenTypeCommand.Execute((CorpusGame.AssemblyFile, CorpusGame.TypeName));
        Assert.Equal([assembly, "Player"], shown);
    });
}
