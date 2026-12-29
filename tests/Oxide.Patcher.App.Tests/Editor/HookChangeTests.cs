using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The statements an IL hook changes: struck through in the code, with the same statements as they read with the hook in the hook's block.
/// </summary>
public sealed class HookChangeTests : IDisposable
{
    private const string _source = """
        namespace Game
        {
            public class Player
            {
                public int Health;
                public int Armor;
                public void Update() { Health++; }
                public void Toggle(int amount)
                {
                    Health += amount;
                    Armor += amount;
                }
                public int Heal(int amount) { Health += amount; return Health; }
            }
        }
        """;

    // Toggle, as it is compiled: 0 nop; 1 ldarg.0; 2 ldarg.0; 3 ldfld Health; 4 ldarg.1; 5 add; 6 stfld Health; 7 to 12 the same for Armor; 13 ret.
    private static readonly MethodSignature _toggle = new(MethodExposure.Public, "System.Void", "Toggle", ["System.Int32"]);

    private const string _health = "Health += amount;";
    private const string _armor = "Armor += amount;";
    private const string _notShown = "Before and after are not shown: ";

    private readonly TempDirectory _temp = new();
    private readonly GameCodeService _code = new();
    private readonly GameAssemblyService _assemblies = new();
    private readonly MethodPreviewService _real;
    private readonly FakeMethodPreviewService _previews = new();
    private readonly List<IDisposable> _disposables = [];

    public HookChangeTests()
    {
        _real = new MethodPreviewService(_code);
        _previews.OnPreview = _real.PreviewAsync;
        _previews.OnWeave = _real.WeaveAsync;
        _previews.OnPreviewThrough = _real.PreviewThroughAsync;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        _real.Dispose();
        _code.Dispose();
        _assemblies.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public Task A_replacement_inside_a_statement_strikes_it_and_adds_it_as_it_reads_with_the_hook() => UiThread.RunAsync(async () =>
    {
        var own = Modify("Five", 4, 1, Ins("ldc_i4_5"));
        var viewModel = await LoadAsync(await OpenAsync(own), own);

        var struck = Assert.Single(Struck(viewModel));
        Assert.Equal(_health, struck.Text.Trim());
        Assert.Equal(CodeLineKind.Game, struck.Kind);
        var added = Assert.Single(Added(viewModel));
        Assert.Equal("Health += 5;", added.Text.Trim());
        Assert.Equal(struck.Number, added.Number);
        Assert.Null(added.SourceLine);
        Assert.Equal(struck.Text[..^struck.Text.TrimStart().Length], added.Text[..^added.Text.TrimStart().Length]);

        // The struck line, then the header of the hook, then what it reads as.
        var at = viewModel.CodeLines.IndexOf(struck);
        Assert.Equal(CodeLineKind.HookHeader, viewModel.CodeLines[at + 1].Kind);
        Assert.Equal($"this hook · changes line {struck.Number}", viewModel.CodeLines[at + 1].Detail);
        Assert.Same(added, viewModel.CodeLines[at + 2]);
        Assert.Null(viewModel.ChangeNote);

        // The code and the places are those of before; the IL lists the hook as before.
        Assert.Equal(viewModel.Text.Split('\n'), viewModel.CodeLines.Where(static line => line.SourceLine is not null).Select(static line => line.Text));
        Assert.Equal(struck.SourceLine, viewModel.InjectionLine);
        Assert.Equal(["ldc_i4_5"], viewModel.Il.Lines.Where(static row => row.Kind == IlRowKind.OwnHook).Select(static row => row.OpCode));
        viewModel.SelectLineCommand.Execute(struck.SourceLine!.Value);
        Assert.Equal((1, 6), viewModel.HighlightedIlIndexes);
    });

    [Fact]
    public Task An_insertion_inside_a_statement_shows_it_before_and_after_too() => UiThread.RunAsync(async () =>
    {
        var own = Modify("Twice", 5, 0, Ins("ldc_i4_2"), Ins("mul"));
        var viewModel = await LoadAsync(await OpenAsync(own), own);

        Assert.Equal([_health], Texts(Struck(viewModel)));
        Assert.Equal(["Health += amount * 2;"], Texts(Added(viewModel)));
        Assert.Null(viewModel.ChangeNote);
    });

    [Fact]
    public Task A_removal_over_two_statements_strikes_both() => UiThread.RunAsync(async () =>
    {
        // What is left reads "Armor = Health".
        var own = Modify("Copy", 4, 8);
        var viewModel = await LoadAsync(await OpenAsync(own), own);

        var struck = Struck(viewModel);
        Assert.Equal([_health, _armor], Texts(struck));
        var added = Assert.Single(Added(viewModel));
        Assert.Equal("Armor = Health;", added.Text.Trim());
        Assert.Equal(struck[0].Number, added.Number);
        var header = viewModel.CodeLines[viewModel.CodeLines.IndexOf(struck[1]) + 1];
        Assert.Equal($"this hook · changes lines {struck[0].Number}\u2013{struck[1].Number}", header.Detail);
    });

    [Fact]
    public Task An_insertion_between_two_statements_is_drawn_as_before() => UiThread.RunAsync(async () =>
    {
        var own = Modify("Between", 7, 0, Ins("nop"));
        var viewModel = await LoadAsync(await OpenAsync(own), own);

        Assert.Empty(Struck(viewModel));
        Assert.Equal(["// 1 IL instruction, no C# for it"], Texts(Added(viewModel)));
        Assert.Null(viewModel.ChangeNote);
        Assert.Equal(0, _previews.Throughs);
    });

    [Fact]
    public Task A_hook_that_does_not_apply_keeps_the_drawing_and_says_why() => UiThread.RunAsync(async () =>
    {
        var own = Modify("TooMany", 4, 100);
        var viewModel = await LoadAsync(await OpenAsync(own), own);

        Assert.Empty(Struck(viewModel));
        Assert.Equal(["// removes 100 IL instructions, no C# for it"], Texts(Added(viewModel)));
        Assert.Equal(_notShown + "the hook does not apply.", viewModel.ChangeNote);
    });

    [Fact]
    public Task A_change_that_reads_the_same_keeps_the_drawing_and_says_so() => UiThread.RunAsync(async () =>
    {
        var own = Modify("Same", 4, 1, Ins("ldarg_1"));
        var viewModel = await LoadAsync(await OpenAsync(own), own);

        Assert.Empty(Struck(viewModel));
        Assert.Equal(["// replaces 1 IL instruction with 1, no C# for it"], Texts(Added(viewModel)));
        Assert.Equal(_notShown + "the method reads the same with this hook. After shows the result.", viewModel.ChangeNote);
    });

    [Fact]
    public Task The_drawing_follows_the_hook_and_the_hooks_before_it() => UiThread.RunAsync(async () =>
    {
        var own = Modify("Own", 4, 1, Ins("ldc_i4_5"), order: 1);
        var session = await OpenAsync(own);
        var viewModel = await LoadAsync(session, own);
        Assert.Equal(["Health += 5;"], Texts(Added(viewModel)));

        // The instructions.
        await Edit(viewModel, session, own.Id, hook => hook with { Instructions = [Ins("ldc_i4_7")] });
        Assert.Equal([_health], Texts(Struck(viewModel)));
        Assert.Equal(["Health += 7;"], Texts(Added(viewModel)));

        // The place.
        await Edit(viewModel, session, own.Id, hook => hook with { InjectionIndex = 10 });
        Assert.Equal([_armor], Texts(Struck(viewModel)));
        Assert.Equal(["Armor += 7;"], Texts(Added(viewModel)));

        // The number of removed instructions.
        await Edit(viewModel, session, own.Id, hook => hook with { InjectionIndex = 4, RemoveCount = 8, Instructions = [] });
        Assert.Equal([_health, _armor], Texts(Struck(viewModel)));
        Assert.Equal(["Armor = Health;"], Texts(Added(viewModel)));

        // An earlier hook comes: it is in the code, and the change is told on top of it.
        await Edit(viewModel, session, own.Id, hook => hook with { InjectionIndex = 4, RemoveCount = 1, Instructions = [Ins("ldc_i4_5")] });
        session.Apply("add", project => project with
        {
            Layers = [.. project.Layers.Select(layer => layer with { Manifests = [.. layer.Manifests.Select(manifest => manifest with { Hooks = [.. manifest.Hooks, Earlier] })] })],
        });
        await SettleAsync(viewModel);
        Assert.Contains(viewModel.CodeLines, static line => line.Kind == CodeLineKind.EarlierHook);
        Assert.Equal([_health], Texts(Struck(viewModel)));
        Assert.Equal(["Health += 5;"], Texts(Added(viewModel)));
        Assert.Equal(Struck(viewModel)[0].SourceLine, viewModel.InjectionLine);

        // And goes again.
        session.Apply("delete", project => HookEdits.RemoveHook(project, Earlier.Id));
        await SettleAsync(viewModel);
        Assert.DoesNotContain(viewModel.CodeLines, static line => line.Kind == CodeLineKind.EarlierHook);
        Assert.Equal(["Health += 5;"], Texts(Added(viewModel)));
    });

    [Fact]
    public Task The_change_is_not_shown_over_the_game_method_where_earlier_hooks_are_left_out() => UiThread.RunAsync(async () =>
    {
        var own = Modify("Own", 4, 1, Ins("ldc_i4_5"), order: 1);
        var viewModel = await LoadAsync(await OpenAsync(Earlier, own), own);
        Assert.Equal(["Health += 5;"], Texts(Added(viewModel)));

        viewModel.Version = CodeVersion.Original;
        await SettleAsync(viewModel);

        Assert.Empty(Struck(viewModel));
        Assert.Equal(["// replaces 1 IL instruction with 1, no C# for it"], Texts(Added(viewModel)));
        Assert.Equal(_notShown + "they are only shown with the earlier hooks. After shows the result.", viewModel.ChangeNote);
    });

    [Fact]
    public Task A_simple_hook_is_drawn_as_before() => UiThread.RunAsync(async () =>
    {
        var own = CorpusGame.Simple("OnToggle", _toggle, 1) with { IndexBase = IndexBase.Original };
        var viewModel = await LoadAsync(await OpenAsync(own), own);

        Assert.Empty(Struck(viewModel));
        Assert.Equal(["Interface.CallHook(\"OnToggle\");"], Texts(Added(viewModel)));
        Assert.Null(viewModel.ChangeNote);
        Assert.Equal(0, _previews.Throughs);
    });

    private static SimpleHook Earlier => CorpusGame.Simple("OnBefore", _toggle, 1) with { IndexBase = IndexBase.Original };

    private static InstructionData Ins(string opCode) => new(opCode, OpType.None, null, false);

    private static ModifyHook Modify(string name, int index, int remove, params InstructionData[] instructions) => Modify(name, index, remove, instructions, 0);

    private static ModifyHook Modify(string name, int index, int remove, InstructionData instruction, int order) => Modify(name, index, remove, [instruction], order);

    private static ModifyHook Modify(string name, int index, int remove, InstructionData[] instructions, int order) =>
        new(HookId.From(CorpusGame.AssemblyFile, CorpusGame.TypeName, _toggle, name), name, name, null, null, CorpusGame.AssemblyFile, CorpusGame.TypeName, _toggle, "hash", false, null, null, order, null)
        {
            InjectionIndex = index,
            IndexBase = IndexBase.Original,
            RemoveCount = remove,
            Instructions = [.. instructions],
        };

    private static CodeLine[] Struck(MethodCodeViewModel viewModel) => [.. viewModel.CodeLines.Where(static line => line.IsStruck)];

    private static CodeLine[] Added(MethodCodeViewModel viewModel) => [.. viewModel.CodeLines.Where(static line => line.Kind == CodeLineKind.OwnHook)];

    private static string[] Texts(IEnumerable<CodeLine> lines) => [.. lines.Select(static line => line.Text.Trim())];

    private async Task<ProjectSession> OpenAsync(params HookDefinition[] hooks)
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        File.WriteAllBytes(Path.Combine(folder, CorpusGame.AssemblyFile), CorpusCompiler.Compile(_source, "Game", FakeOxideCore.Build()));
        var project = new Project("Change", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [.. hooks], [], [])])]);

        return await EditorCorpus.OpenAsync(_temp, project, "project", Token);
    }

    private async Task<MethodCodeViewModel> LoadAsync(ProjectSession session, HookDefinition hook)
    {
        var viewModel = MethodCodeViewModel.ForHook(hook.Id, session, _code, _assemblies, _previews);
        _disposables.Add(viewModel);
        await viewModel.LoadCommand.ExecuteAsync(null);
        await SettleAsync(viewModel);

        return viewModel;
    }

    private static async Task SettleAsync(MethodCodeViewModel viewModel)
    {
        await viewModel.PreviewWork;
        await viewModel.WeaveWork;
        await viewModel.ChangeWork;
    }

    private static async Task Edit(MethodCodeViewModel viewModel, ProjectSession session, HookId id, Func<ModifyHook, ModifyHook> edit)
    {
        session.Apply("edit", project => project with
        {
            Layers =
            [
                .. project.Layers.Select(layer => layer with
                {
                    Manifests = [.. layer.Manifests.Select(manifest => manifest with { Hooks = [.. manifest.Hooks.Select(hook => hook.Id == id ? edit((ModifyHook)hook) : hook)] })],
                }),
            ],
        });
        await SettleAsync(viewModel);
    }
}
