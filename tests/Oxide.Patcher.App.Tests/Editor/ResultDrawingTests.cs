using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// A hook whose instruction has no C# statement is drawn where, and as, the method with it decompiles, when that only adds lines.
/// </summary>
public sealed class ResultDrawingTests : IDisposable
{
    private const string _source = """
        namespace Game
        {
            public class Player
            {
                public int Health;
                public int Armor;
                public void Update() { Health++; }
                public void Early(int amount)
                {
                    if (amount <= 0)
                    {
                        return;
                    }
                    Health += amount;
                    if (amount > 5)
                    {
                        return;
                    }
                    Armor += amount;
                }
            }
        }
        """;

    // Early, as it is compiled: 7 and 8 are the first jump, 11 starts "Health += amount;", 31 is the closing "ret", which the two "return"s jump to.
    private static readonly MethodSignature _early = new(MethodExposure.Public, "System.Void", "Early", ["System.Int32"]);

    private const int _jump = 7;
    private const int _inBlock = 11;
    private const int _return = 31;

    private const string _noStatement = "The decompiled code has no statement for this instruction: the compiler generated it (a jump, a clean-up block, a temporary variable) or the decompiler folded it into other code.";
    private const string _afterShows = " After shows the result.";

    private readonly TempDirectory _temp = new();
    private readonly GameCodeService _code = new();
    private readonly GameAssemblyService _assemblies = new();
    private readonly MethodPreviewService _real;
    private readonly FakeMethodPreviewService _previews = new();
    private readonly List<IDisposable> _disposables = [];

    public ResultDrawingTests()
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
    public Task A_hook_before_a_return_that_is_jumped_to_is_drawn_where_the_method_with_it_has_it() => UiThread.RunAsync(async () =>
    {
        var own = Simple("OnEarly", _return);
        var viewModel = await LoadAsync(await OpenAsync(own), own);

        var added = Assert.Single(Added(viewModel));
        Assert.Equal("Interface.CallHook(\"OnEarly\");", added.Text.Trim());
        Assert.True(added.IsOwn);
        Assert.Null(added.Number);
        Assert.Null(added.SourceLine);
        Assert.Equal(own.Id, added.Hook);

        // Behind its header, in front of the closing brace of the method.
        var at = viewModel.CodeLines.IndexOf(added);
        var header = viewModel.CodeLines[at - 1];
        Assert.Equal((CodeLineKind.HookHeader, "OnEarly", "this hook \u00b7 1 line"), (header.Kind, header.Text, header.Detail));
        Assert.Equal("}", viewModel.CodeLines[at + 1].Text);
        Assert.Equal(viewModel.Text.TrimEnd().Split('\n').Length, viewModel.CodeLines[at + 1].SourceLine);
        Assert.Equal(viewModel.CodeLines[at + 1].SourceLine, viewModel.DrawnLine);
        Assert.Equal(added.Text[..^added.Text.TrimStart().Length], viewModel.CodeLines[at - 2].Text[..^viewModel.CodeLines[at - 2].Text.TrimStart().Length]);

        // The code, the places and the IL are as they were; nothing says the hook has no statement.
        Assert.Equal(viewModel.Text.Split('\n'), viewModel.CodeLines.Where(static line => line.SourceLine is not null).Select(static line => line.Text));
        Assert.DoesNotContain(viewModel.CodeLines, static line => line.IsStruck);
        Assert.Null(viewModel.InjectionNote);
        Assert.Null(viewModel.InjectionLine);
        Assert.Null(viewModel.ChangeNote);
        Assert.Contains(viewModel.Il.Lines, static row => row.Kind == IlRowKind.OwnHook);
        Assert.False(viewModel.OfferForLine(viewModel.LineCount).IsAvailable);
    });

    [Fact]
    public Task A_result_that_rewrites_a_line_keeps_the_note_and_says_After_has_it() => UiThread.RunAsync(async () =>
    {
        // In front of the jump of the first condition: with the hook the condition is told differently.
        var own = Simple("OnEarly", _jump);
        var viewModel = await LoadAsync(await OpenAsync(own), own);

        Assert.Empty(Added(viewModel));
        Assert.Equal(_noStatement + _afterShows, viewModel.InjectionNote);
        Assert.Null(viewModel.DrawnLine);
    });

    [Fact]
    public Task A_result_that_only_renames_a_variable_is_not_drawn() => UiThread.RunAsync(async () =>
    {
        var own = Simple("OnEarly", _return);
        _previews.OnPreviewThrough = async (session, folder, method, hook, token) =>
        {
            var made = await _real.PreviewThroughAsync(session, folder, method, hook, token);
            var code = made.Code!;

            return made with
            {
                Code = new DecompiledMethod(code.Text.Replace("amount", "value", StringComparison.Ordinal), code.Statements, code.UnmappedStatements),
            };
        };
        var viewModel = await LoadAsync(await OpenAsync(own), own);

        Assert.Empty(Added(viewModel));
        Assert.Equal(_noStatement + _afterShows, viewModel.InjectionNote);
    });

    [Fact]
    public Task A_result_that_reads_the_same_keeps_the_note_alone() => UiThread.RunAsync(async () =>
    {
        var own = Modify("Nothing", _return, 0, Ins("nop"));
        var viewModel = await LoadAsync(await OpenAsync(own), own);

        Assert.Empty(Added(viewModel));
        Assert.Equal(_noStatement, viewModel.InjectionNote);
    });

    [Fact]
    public Task A_hook_that_does_not_apply_keeps_the_note_alone() => UiThread.RunAsync(async () =>
    {
        var own = Modify("TooMany", _return, 100);
        var viewModel = await LoadAsync(await OpenAsync(own), own);

        Assert.Empty(Added(viewModel));
        Assert.Equal(_noStatement, viewModel.InjectionNote);
    });

    [Fact]
    public Task Nothing_is_drawn_while_the_result_is_being_made() => UiThread.RunAsync(async () =>
    {
        var own = Simple("OnEarly", _return);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _previews.OnPreviewThrough = async (session, folder, method, hook, token) =>
        {
            await gate.Task;

            return await _real.PreviewThroughAsync(session, folder, method, hook, token);
        };
        var viewModel = MethodCodeViewModel.ForHook(own.Id, await OpenAsync(own), _code, _assemblies, _previews);
        _disposables.Add(viewModel);
        await viewModel.LoadCommand.ExecuteAsync(null);
        await viewModel.PreviewWork;
        await viewModel.WeaveWork;

        Assert.Empty(Added(viewModel));
        Assert.Equal(_noStatement, viewModel.InjectionNote);

        gate.SetResult();
        await viewModel.ChangeWork;

        Assert.Equal(["Interface.CallHook(\"OnEarly\");"], Texts(Added(viewModel)));
        Assert.Null(viewModel.InjectionNote);
    });

    [Fact]
    public Task The_drawing_follows_the_hook() => UiThread.RunAsync(async () =>
    {
        var own = Simple("OnEarly", _return);
        var session = await OpenAsync(own);
        var viewModel = await LoadAsync(session, own);
        Assert.Equal(["Interface.CallHook(\"OnEarly\");"], Texts(Added(viewModel)));

        await Edit(viewModel, session, own.Id, hook => hook with { HookName = "OnLate" });
        Assert.Equal(["Interface.CallHook(\"OnLate\");"], Texts(Added(viewModel)));
        Assert.Null(viewModel.InjectionNote);

        // To a statement: drawn there, as a hook with a statement is.
        await Edit(viewModel, session, own.Id, hook => hook with { InjectionIndex = _inBlock });
        Assert.Equal(["Interface.CallHook(\"OnLate\");"], Texts(Added(viewModel)));
        Assert.NotNull(viewModel.InjectionLine);
        Assert.Null(viewModel.DrawnLine);
    });

    [Fact]
    public Task The_lines_of_an_earlier_hook_stay_its_own() => UiThread.RunAsync(async () =>
    {
        // The earlier hook reads the same and stands at the same place.
        var earlier = Simple("OnBefore", _return) with { HookName = "OnEarly" };
        var own = Simple("OnEarly", _return) with { Order = 1 };
        var viewModel = await LoadAsync(await OpenAsync(earlier, own), own);

        var added = Assert.Single(Added(viewModel));
        var first = Assert.Single(viewModel.CodeLines, static line => line.Kind == CodeLineKind.EarlierHook && line.Text.Contains("CallHook", StringComparison.Ordinal));
        Assert.Equal(earlier.Id, first.Hook);
        Assert.Equal(viewModel.CodeLines.IndexOf(first) + 2, viewModel.CodeLines.IndexOf(added));
        Assert.Null(viewModel.InjectionNote);
    });

    [Fact]
    public Task The_game_method_without_the_earlier_hooks_is_not_drawn_into() => UiThread.RunAsync(async () =>
    {
        var earlier = Simple("OnBefore", _inBlock);
        var own = Simple("OnEarly", _return) with { Order = 1 };
        var viewModel = await LoadAsync(await OpenAsync(earlier, own), own);
        Assert.Equal(["Interface.CallHook(\"OnEarly\");"], Texts(Added(viewModel)));

        viewModel.Version = CodeVersion.Original;
        await SettleAsync(viewModel);

        Assert.Empty(Added(viewModel));
        Assert.Equal(_noStatement + _afterShows, viewModel.InjectionNote);
    });

    private static SimpleHook Simple(string name, int index) => CorpusGame.Simple(name, _early, index) with { IndexBase = IndexBase.Original };

    private static InstructionData Ins(string opCode) => new(opCode, OpType.None, null, false);

    private static ModifyHook Modify(string name, int index, int remove, params InstructionData[] instructions) =>
        new(HookId.From(CorpusGame.AssemblyFile, CorpusGame.TypeName, _early, name), name, name, null, null, CorpusGame.AssemblyFile, CorpusGame.TypeName, _early, "hash", false, null, null, 0, null)
        {
            InjectionIndex = index,
            IndexBase = IndexBase.Original,
            RemoveCount = remove,
            Instructions = [.. instructions],
        };

    private static CodeLine[] Added(MethodCodeViewModel viewModel) => [.. viewModel.CodeLines.Where(static line => line.Kind == CodeLineKind.OwnHook)];

    private static string[] Texts(IEnumerable<CodeLine> lines) => [.. lines.Select(static line => line.Text.Trim())];

    private async Task<ProjectSession> OpenAsync(params HookDefinition[] hooks)
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        File.WriteAllBytes(Path.Combine(folder, CorpusGame.AssemblyFile), CorpusCompiler.Compile(_source, "Game", FakeOxideCore.Build()));
        var project = new Project("Result", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [.. hooks], [], [])])]);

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

    private static async Task Edit(MethodCodeViewModel viewModel, ProjectSession session, HookId id, Func<SimpleHook, SimpleHook> edit)
    {
        session.Apply("edit", project => project with
        {
            Layers =
            [
                .. project.Layers.Select(layer => layer with
                {
                    Manifests = [.. layer.Manifests.Select(manifest => manifest with { Hooks = [.. manifest.Hooks.Select(hook => hook.Id == id ? edit((SimpleHook)hook) : hook)] })],
                }),
            ],
        });
        await SettleAsync(viewModel);
    }
}
