using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Decompile.Browsing.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The code browser of the editor, over the real services and a tiny game on disk.
/// </summary>
public sealed class EditorCodeBrowserTests
{
    [Fact]
    public Task The_browser_opens_tabs_makes_hooks_and_goes_to_them() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var browser = rig.Editor.CodeBrowser!;
        await browser.LoadCommand.ExecuteAsync(null);
        var assembly = browser.Roots.Single(root => root.Name == CorpusGame.AssemblyFile);
        Assert.Same(assembly, browser.Roots[0]);
        Assert.Equal(2, assembly.HookCount);

        await browser.ExpandCommand.ExecuteAsync(assembly);
        var space = assembly.Children.Single(node => node.Name == "Game");
        await browser.ExpandCommand.ExecuteAsync(space);
        var player = space.Children.Single(node => node.Name == "Player");
        await browser.ExpandCommand.ExecuteAsync(player);
        var heal = player.Children.Single(node => node.Name == "Heal");

        browser.OpenCommand.Execute(heal);
        Assert.Equal(TabId.ForMethod(NavigationRig.Heal), rig.Editor.SelectedTab!.Id);

        browser.GoToHookCommand.Execute(heal);
        Assert.Equal(NavigationRig.HealHook.Id, rig.Editor.SelectedTab!.HookId);

        browser.OpenCommand.Execute(player);
        var info = Assert.IsType<TypeInfoViewModel>(rig.Editor.SelectedTab!.Content);
        await BrowserRig.WaitAsync(() => !info.Members.IsEmpty);
        Assert.Equal("public class Player", info.Declaration);
        info.OpenCommand.Execute(info.Members.Single(group => group.Kind == MemberKind.Method).Members.Single(member => member.Name == "Update"));
        Assert.Equal(TabId.ForMethod(NavigationRig.Update), rig.Editor.SelectedTab!.Id);

        browser.HookThisMethodCommand.Execute(heal);
        await BrowserRig.WaitAsync(() => rig.Hooks().Count == 3);
        Assert.Equal(2, heal.HookCount);
        Assert.Equal(3, assembly.HookCount);

        rig.Editor.Dispose();
        Assert.Equal(0, rig.Code.ListenerCount);
    });
}
