using System.Windows.Controls;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Decompile.Browsing.Models;
using Oxide.Patcher.Desktop.Views.Code;

namespace Oxide.Patcher.Desktop.Tests.Support;

/// <summary>
/// An editor window whose Code page browses a scripted game: two assemblies, the first one the project's.
/// </summary>
internal sealed class CodePageRig : IDisposable
{
    public const string Player = "Game.BasePlayer";

    private CodePageRig(EditorRig editor, FakeCodeBrowser browser, FakeGameCode code)
    {
        Editor = editor;
        Browser = browser;
        Code = code;
    }

    public EditorRig Editor { get; }

    public FakeCodeBrowser Browser { get; }

    public FakeGameCode Code { get; }

    public CodeBrowserViewModel ViewModel => Editor.ViewModel.CodeBrowser!;

    public TreeView Tree => Editor.Find<TreeView>("Game code");

    public TextBox SearchBox => Editor.Find<TextBox>("Search the game's code");

    /// <summary>
    /// The list of the results; it is there, though not on the screen, while nothing is searched for.
    /// </summary>
    public ListBox Results => (ListBox)WindowHelpers.Descendants<CodeSearchResultsView>(Editor.Window).Single().FindName("List");

    /// <summary>
    /// The window with the Hooks page in front; <paramref name="fill"/> adds to the game.
    /// </summary>
    public static async Task<CodePageRig> CreateAsync(Action<FakeCodeBrowser>? fill = null)
    {
        var browser = new FakeCodeBrowser();
        browser.Add(EditorProjects.Main, "Game", "BasePlayer", FakeCodeBrowser.Method(FakeCodeBrowser.Heal), FakeCodeBrowser.Member(MemberKind.Field, "health"));
        browser.Add("AAA.Other.dll", "Other", "Thing");
        fill?.Invoke(browser);
        var code = new FakeGameCode { Browser = browser };
        var editor = await EditorRig.ShowAsync(code: code);
        editor.Window.Width = 1280;
        editor.Window.Height = 800;
        await editor.SettleAsync();

        return new CodePageRig(editor, browser, code);
    }

    /// <summary>
    /// Puts the Code page in front and waits for the assemblies.
    /// </summary>
    public async Task ShowCodeAsync()
    {
        Editor.Find<RadioButton>("Code").IsChecked = true;
        await Editor.SettleAsync();
        await ViewModel.RootsTask;
        await Editor.SettleAsync();
    }

    public async Task SearchAsync(string text, params SearchResult[] found)
    {
        Browser.Found.Clear();
        Browser.Found.AddRange(found);
        SearchBox.Text = text;
        await StaRunner.WaitUntilAsync(() => ViewModel.SearchResults.Count == found.Length && !ViewModel.IsSearching);
        await Editor.SettleAsync();
    }

    public static SearchResult HealResult { get; } =
        new(MemberKind.Method, EditorProjects.Main, Player, "public System.Void Heal(System.Single)", FakeCodeBrowser.Heal, 100);

    public static SearchResult TypeResult { get; } = new(MemberKind.NestedType, EditorProjects.Main, Player, "BasePlayer", null, 90);

    /// <summary>
    /// The row on the screen of the node with a name.
    /// </summary>
    public TreeViewItem Row(string name) =>
        WindowHelpers.Descendants<TreeViewItem>(Tree).Single(item => item.DataContext is CodeNodeViewModel node && node.Name == name);

    /// <summary>
    /// Opens a row and waits for what is below it.
    /// </summary>
    public async Task<TreeViewItem> ExpandAsync(string name)
    {
        var row = Row(name);
        row.IsExpanded = true;
        await ((CodeNodeViewModel)row.DataContext).LoadTask;
        await Editor.SettleAsync();

        return row;
    }

    /// <summary>
    /// Opens the project's assembly, its namespace and its type; returns the row of the method.
    /// </summary>
    public async Task<TreeViewItem> ExpandToHealAsync()
    {
        _ = await ExpandAsync(EditorProjects.Main);
        _ = await ExpandAsync("Game");
        _ = await ExpandAsync("BasePlayer");

        return Row("Heal");
    }

    public void Dispose() => Editor.Dispose();
}
