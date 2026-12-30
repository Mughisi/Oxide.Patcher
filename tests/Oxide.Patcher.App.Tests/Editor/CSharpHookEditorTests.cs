using System.ComponentModel;
using Mono.Cecil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// A project with C# hooks in the editor: they are listed, open, and can be moved, renamed and deleted like the others; their code is only shown.
/// </summary>
public sealed class CSharpHookEditorTests : IDisposable
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    private readonly TempDirectory _temp = new();
    private readonly FakeGameAssemblyService _assemblies = new();
    private readonly GameCodeService _code = new();
    private readonly List<IDisposable> _disposables = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // In front of "return Health;" of Player.Heal.
    private static CSharpHook Insert { get; } =
        EditorCorpus.CSharp("OnHeal", CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, "Interface.CallHook(\"OnHeal\", this);") with { InjectionIndex = 7 };

    private static CSharpHook Replace { get; } = Insert with { Mode = CSharpHookMode.Replace, ReplaceCount = 2 };

    private static CSharpHook Whole { get; } = Insert with { Mode = CSharpHookMode.ReplaceBody, InjectionIndex = 0, Source = ["return 5;"] };

    public void Dispose()
    {
        foreach (var disposable in Enumerable.Reverse(_disposables))
        {
            disposable.Dispose();
        }

        _code.Dispose();
        _temp.Dispose();
    }

    private async Task<(ProjectSession Session, EditorViewModel Editor)> CreateAsync(params HookDefinition[] hooks)
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        var assembly = AssemblyDefinition.ReadAssembly(Path.Combine(folder, CorpusGame.AssemblyFile));
        _disposables.Add(assembly);
        var type = assembly.MainModule.GetType(CorpusGame.TypeName);
        _assemblies.OnFind = (_, hook) => type.Methods.Single(method => method.Name == hook.Signature.Name);
        var project = new Project("CSharp", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [.. hooks], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "project", Token);
        var previews = new MethodPreviewService(_code);
        _disposables.Add(previews);
        var editor = new EditorViewModel(session, new FakeDialogService(), new FakeFilePickerService(), new FakeWindowService(), _assemblies, new FakePatchRunner(), code: _code, previews: previews);
        _disposables.Add(editor);

        return (session, editor);
    }

    private static async Task<CSharpHookViewModel> OpenAsync(EditorViewModel editor, HookId id, Func<MethodCodeViewModel, bool>? until = null)
    {
        editor.OpenHookCommand.Execute(id);
        var tab = Assert.IsType<CSharpHookViewModel>(editor.SelectedTab!.Content);
        var pane = tab.OriginalCode!;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool Ready() => pane.State == CodeViewState.Ready && pane.Il.State == MethodListingState.Ready && until?.Invoke(pane) != false;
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

        return tab;
    }

    [Fact]
    public Task A_project_with_a_csharp_hook_opens_and_the_hook_can_be_selected() => UiThread.RunAsync(async () =>
    {
        var (_, editor) = await CreateAsync(Insert, CorpusGame.Simple("OnUpdate", CorpusGame.Update));

        Assert.Equal(HookKind.CSharp, editor.HookList.Items.Single(row => row.Name == Insert.Name).Kind);
        editor.HookList.KindFilter = HookKindFilter.CSharp;
        Assert.Equal([Insert.Name], editor.HookList.Items.Where(row => !row.IsFilteredOut).Select(row => row.Name));

        var tab = await OpenAsync(editor, Insert.Id);

        Assert.Equal(HookKind.CSharp, tab.Kind);
        Assert.False(tab.HasKindChoice);
        Assert.Equal(7, tab.InjectionIndex);
        Assert.Equal(IndexBase.Modified, tab.IndexBase);
        Assert.Equal(7, tab.OriginalCode!.Il.InjectionIndex);
        Assert.True(tab.Where.ShowsLine);
        Assert.Contains("return Health;", tab.Where.TargetText, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_csharp_hook_can_be_moved_and_renamed_and_keeps_its_code() => UiThread.RunAsync(async () =>
    {
        var (session, editor) = await CreateAsync(Insert);
        var tab = await OpenAsync(editor, Insert.Id);

        Assert.True(tab.MoveTo(new NewHookPlace(1, IndexBase.Modified)));
        tab.HookName = "OnHealed";
        Assert.True(tab.Commit());

        Assert.Equal(Insert with { InjectionIndex = 1, HookName = "OnHealed" }, HookEdits.Find(session.Project, Insert.Id)!.Value.Hook);
    });

    [Fact]
    public Task Code_that_replaces_instructions_is_shown_by_number() => UiThread.RunAsync(async () =>
    {
        var (_, editor) = await CreateAsync(Replace);

        var tab = await OpenAsync(editor, Replace.Id);

        Assert.True(tab.Where.IsNumbered);
        Assert.Equal("#7", tab.Where.PositionText);
        Assert.StartsWith("Replaces 2 instructions from this one", tab.Where.Note, StringComparison.Ordinal);
    });

    [Fact]
    public Task Code_that_replaces_the_method_has_no_place_in_it() => UiThread.RunAsync(async () =>
    {
        var (_, editor) = await CreateAsync(Whole);

        var tab = await OpenAsync(editor, Whole.Id);

        Assert.Equal("the whole method", tab.Where.PositionText);
        Assert.False(tab.Where.PreviousCommand.CanExecute(null));
        Assert.False(tab.Where.NextCommand.CanExecute(null));
    });

    [Theory]
    [InlineData(CSharpHookMode.Insert, 1)]
    [InlineData(CSharpHookMode.Replace, 2)]
    [InlineData(CSharpHookMode.ReplaceBody, 1)]
    public void The_place_covers_what_the_code_replaces(CSharpHookMode mode, int covered) =>
        Assert.Equal((7, IndexBase.Modified, covered), HookEdits.PlaceOf(Replace with { Mode = mode }));

    [Fact]
    public void Another_kind_cannot_be_edited_as_CSharp_and_CSharp_cannot_be_converted()
    {
        var simple = CorpusGame.Simple("OnUpdate", CorpusGame.Update);
        var project = new Project("P", "unused", null, [new Layer("base", LayerRole.Base, false, null, [new Manifest(CorpusGame.AssemblyFile, [Insert, simple], [], [])])]);

        Assert.Contains("not a C# hook", Assert.Throws<ArgumentException>(() => HookEdits.UpdateCSharp(project, simple.Id, hook => hook)).Message, StringComparison.Ordinal);
        Assert.Contains("is a C# hook", Assert.Throws<ArgumentException>(() => HookEdits.ConvertToModify(project, Insert.Id, [], 0)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CSharpHookMode.Insert, 0, "a();|b();", "a();|b();")]
    [InlineData(CSharpHookMode.Insert, 0, "", "// no code")]
    [InlineData(CSharpHookMode.Replace, 1, "a();", "// replaces 1 IL instruction with:|a();")]
    [InlineData(CSharpHookMode.Replace, 3, "", "// removes 3 IL instructions")]
    [InlineData(CSharpHookMode.ReplaceBody, 0, "a();", "// replaces the whole method with:|a();")]
    public void The_text_of_a_csharp_hook_is_its_code(CSharpHookMode mode, int count, string source, string expected) =>
        Assert.Equal(expected.Split('|'), HookCodeText.Of(Insert with { Mode = mode, ReplaceCount = count, Source = [.. source.Split('|')] }, default));

    [Theory]
    [InlineData(CSharpHookMode.Insert, new int[0])]
    [InlineData(CSharpHookMode.Replace, new[] { 1, 2, 3, 4, 5, 6 })]
    [InlineData(CSharpHookMode.ReplaceBody, new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 })]
    public Task The_il_shows_what_the_code_replaces_as_removed(CSharpHookMode mode, int[] removed) => UiThread.RunAsync(async () =>
    {
        var hook = Whole with { Mode = mode, InjectionIndex = 1, ReplaceCount = 6, Source = [mode == CSharpHookMode.ReplaceBody ? "return 5;" : "Health = 1;"] };
        var (_, editor) = await CreateAsync(hook);

        var tab = await OpenAsync(editor, hook.Id, pane => pane.Il.Lines.Any(row => row.Kind == IlRowKind.OwnHook));

        Assert.Equal(removed, tab.OriginalCode!.Il.Lines.Where(row => row.Kind == IlRowKind.Removed).Select(row => row.Index));
    });
}
