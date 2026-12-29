using Mono.Cecil;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Review;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The game files change on disk while the editor is open: what was read of them is read again, and no hook is made from what was read before.
/// </summary>
public sealed class EditorGameFilesTests
{
    private const string _stale = "game files changed";

    private const string _return = "return Health;";

    private const string _added = "Health++;";

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    private static MethodKey Heal => NavigationRig.Heal;

    /// <summary>
    /// The hash and the instructions of a method as the file on disk has it.
    /// </summary>
    private static (string Hash, int Last) OnDisk(string gameFolder, MethodKey key, string file = CorpusGame.AssemblyFile)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(Path.Combine(gameFolder, file))));
        var method = new AssemblyIndex(assembly).FindMethod(key.TypeName, key.Signature)!;

        return (MethodHasher.Hash(method), method.Body.Instructions.Count - 1);
    }

    private static async Task<SimpleHook?> HookHereAsync(NavigationRig rig, MethodCodeViewModel pane, string text)
    {
        var before = rig.Hooks().Select(static hook => hook.Id).ToHashSet();
        pane.SelectLineCommand.Execute(NavigationRig.LineOf(pane, text));
        pane.HookHereCommand.Execute(null);
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;

        return (SimpleHook?)rig.Hooks().SingleOrDefault(hook => !before.Contains(hook.Id));
    }

    private static async Task<MethodCodeViewModel> OpenReadyAsync(NavigationRig rig)
    {
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);

        return view;
    }

    [Fact]
    public Task Activating_the_window_after_a_game_update_reads_the_open_code_and_the_browser_again() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync(healOff: true);
        var view = await OpenReadyAsync(rig);
        var browser = rig.Editor.CodeBrowser!;
        await browser.LoadCommand.ExecuteAsync(null);
        var reads = rig.Code.BrowserRequests.Count;
        var order = new List<string>();
        var invalidateAssemblies = rig.Assemblies.OnInvalidate!;
        var invalidateCode = rig.Code.OnInvalidate!;
        rig.Assemblies.OnInvalidate = folder =>
        {
            order.Add("assemblies");
            invalidateAssemblies(folder);
        };
        rig.Code.OnInvalidate = folder =>
        {
            order.Add("code");
            invalidateCode(folder);
        };

        CorpusGame.WriteUpdatedBuild(rig.GameFolder);
        rig.Editor.Refresh();
        await rig.Editor.GameFilesCheck.WaitAsync(_timeout);
        await NavigationRig.WaitForReadyAsync(view);
        await browser.RootsTask.WaitAsync(_timeout);

        // The views read the IL from the assembly service inside the code service's event: it has to forget first.
        Assert.Equal(["assemblies", "code"], order);
        Assert.Contains(_added, view.Text, StringComparison.Ordinal);
        Assert.Equal(OnDisk(rig.GameFolder, Heal).Last + 1, view.Il.Rows.Length);
        Assert.True(rig.Code.BrowserRequests.Count > reads);
        Assert.Null(rig.Editor.Error);

        var hook = await HookHereAsync(rig, view, _return);

        Assert.NotNull(hook);
        Assert.Equal(view.HighlightedIlIndexes?.From ?? hook.InjectionIndex, hook.InjectionIndex);
        Assert.Equal(OnDisk(rig.GameFolder, Heal).Hash, hook.MsilHash);
    });

    [Fact]
    public Task Activating_the_window_when_no_game_file_changed_reads_nothing_again() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var view = await OpenReadyAsync(rig);
        var decompiled = rig.Code.Decompilations.Count;
        var looked = rig.Assemblies.Lookups.Count;

        rig.Editor.Refresh();
        await rig.Editor.GameFilesCheck.WaitAsync(_timeout);

        Assert.Empty(rig.Assemblies.Invalidations);
        Assert.Empty(rig.Code.Invalidations);
        Assert.Equal(decompiled, rig.Code.Decompilations.Count);
        Assert.Equal(looked, rig.Assemblies.Lookups.Count);
        Assert.Equal(CodeViewState.Ready, view.State);
    });

    [Theory]
    [InlineData("updated")]
    [InlineData("original made")]
    [InlineData("original deleted")]
    public Task Hook_here_on_code_that_is_not_on_disk_any_more_makes_no_hook_and_reads_it_again(string change) => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync(healOff: true);
        var original = Path.Combine(rig.GameFolder, "Game_Original.dll");
        if (change == "original deleted")
        {
            // The view reads the copy; the player restores the game files and deletes it, as the patcher's own warning says.
            CorpusGame.WriteUpdatedBuild(rig.GameFolder, "Game_Original.dll");
        }

        var view = await OpenReadyAsync(rig);
        switch (change)
        {
            case "updated":
                CorpusGame.WriteUpdatedBuild(rig.GameFolder);
                break;
            case "original made":
                CorpusGame.WriteUpdatedBuild(rig.GameFolder, "Game_Original.dll");
                break;
            default:
                File.Delete(original);
                break;
        }

        var project = rig.Session.Project;

        // The window was not activated: the views still show what was read before.
        var refused = await HookHereAsync(rig, view, _return);

        Assert.Null(refused);
        Assert.Equal(project, rig.Session.Project);
        Assert.Contains(_stale, rig.Editor.Error, StringComparison.Ordinal);
        Assert.Single(rig.Assemblies.Invalidations);
        Assert.Single(rig.Code.Invalidations);
        await NavigationRig.WaitForReadyAsync(view);
        Assert.Equal(change != "original deleted", view.Text.Contains(_added, StringComparison.Ordinal));

        // The second try is made from what is on disk now.
        view.SelectLineCommand.Execute(NavigationRig.LineOf(view, _return));
        var expected = view.HighlightedIlIndexes!.Value.From;
        var hook = await HookHereAsync(rig, view, _return);

        Assert.NotNull(hook);
        Assert.Null(rig.Editor.Error);
        Assert.Equal(expected, hook.InjectionIndex);
        Assert.Equal(OnDisk(rig.GameFolder, Heal, change == "original made" ? "Game_Original.dll" : CorpusGame.AssemblyFile).Hash, hook.MsilHash);
    });

    [Fact]
    public Task Hook_this_method_from_the_browser_after_a_game_update_is_refused_once() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var browser = rig.Editor.CodeBrowser!;
        await browser.LoadCommand.ExecuteAsync(null);
        await browser.ExpandCommand.ExecuteAsync(browser.Roots.Single(root => root.Name == CorpusGame.AssemblyFile));
        var count = rig.Hooks().Count;
        CorpusGame.WriteUpdatedBuild(rig.GameFolder);

        await rig.Editor.HookThisMethodCommand.ExecuteAsync(new HookRequestedEventArgs(Heal, null));

        Assert.Contains(_stale, rig.Editor.Error, StringComparison.Ordinal);
        Assert.Equal(count, rig.Hooks().Count);

        await rig.Editor.HookThisMethodCommand.ExecuteAsync(new HookRequestedEventArgs(Heal, null));

        Assert.Null(rig.Editor.Error);
        var hook = Assert.IsType<SimpleHook>(Assert.Single(rig.Hooks().Skip(count)));
        Assert.Equal(OnDisk(rig.GameFolder, Heal).Hash, hook.MsilHash);
    });

    [Fact]
    public Task A_request_carries_the_hash_of_the_body_the_pane_showed() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync(healOff: true);
        var view = await OpenReadyAsync(rig);
        List<string?> hashes = [];
        view.HookRequested += (_, e) => hashes.Add(e.BodyHash);
        view.SelectLineCommand.Execute(NavigationRig.LineOf(view, _return));

        view.HookHereCommand.Execute(null);
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;
        view.HookMethodCommand.Execute(null);
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;

        var hash = OnDisk(rig.GameFolder, Heal).Hash;
        Assert.Equal([hash, hash], hashes);
    });

    // The files can be read again between the click and the lookup: the stamps are then those of the new files, and only the body tells that the index is old.
    [Fact]
    public Task A_reload_between_the_request_and_the_lookup_makes_no_hook() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync(healOff: true);
        var view = await OpenReadyAsync(rig);
        var find = rig.Assemblies.OnFindAsync!;
        var lookup = new TaskCompletionSource();
        var held = false;
        rig.Assemblies.OnFindAsync = async (folder, hook, token) =>
        {
            if (!held)
            {
                held = true;
                await lookup.Task;
            }

            return await find(folder, hook, token);
        };
        view.SelectLineCommand.Execute(NavigationRig.LineOf(view, _return));
        var count = rig.Hooks().Count;
        view.HookHereCommand.Execute(null);

        CorpusGame.WriteUpdatedBuild(rig.GameFolder);
        rig.Editor.Refresh();
        await rig.Editor.GameFilesCheck.WaitAsync(_timeout);
        await NavigationRig.WaitForReadyAsync(view);
        lookup.SetResult();
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;

        Assert.Equal(count, rig.Hooks().Count);
        Assert.Contains(_stale, rig.Editor.Error, StringComparison.Ordinal);
    });

    [Fact]
    public Task The_window_does_not_wait_for_the_check_and_asks_again_when_activated_meanwhile() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        _ = await OpenReadyAsync(rig);
        var answers = new Queue<TaskCompletionSource<bool>>([new(), new()]);
        var first = answers.Peek();
        var second = answers.Last();
        rig.Assemblies.OnHasChangedAsync = async (_, _) => await answers.Dequeue().Task;

        // A share that does not answer: activating returns, and activating again does not start a second look beside the first.
        rig.Editor.Refresh();
        rig.Editor.Refresh();
        rig.Editor.Refresh();
        var check = rig.Editor.GameFilesCheck;

        Assert.False(check.IsCompleted);
        Assert.Single(rig.Assemblies.ChangeChecks);

        // It may have looked before the change that the later activation is about: it looks once more.
        first.SetResult(false);
        second.SetResult(false);
        await check.WaitAsync(_timeout);

        Assert.Equal(2, rig.Assemblies.ChangeChecks.Count);
        Assert.Empty(rig.Assemblies.Invalidations);
    });

    [Fact]
    public Task A_check_that_answers_after_the_editor_is_closed_changes_nothing() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var answer = new TaskCompletionSource<bool>();
        rig.Assemblies.OnHasChangedAsync = async (_, _) => await answer.Task;
        rig.Editor.Refresh();

        rig.Editor.Dispose();
        answer.SetResult(true);
        await rig.Editor.GameFilesCheck.WaitAsync(_timeout);

        Assert.Empty(rig.Assemblies.Invalidations);
        Assert.Empty(rig.Code.Invalidations);
    });

    [Fact]
    public Task A_patched_file_without_its_copy_is_named_as_a_reason_no_method_is_found() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        CorpusGame.WritePatchedBuild(rig.GameFolder);
        var count = rig.Hooks().Count;

        await rig.Editor.HookThisMethodCommand.ExecuteAsync(new HookRequestedEventArgs(Heal, null));

        Assert.Equal(count, rig.Hooks().Count);
        Assert.Contains("already patched", rig.Editor.Error, StringComparison.Ordinal);
        Assert.Contains("_Original", rig.Editor.Error, StringComparison.Ordinal);
    });
}
