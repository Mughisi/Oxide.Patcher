using System.Collections.Immutable;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// "Before | After | Combined" of the code pane of a hook: the method without the hook, with it, and as today.
/// </summary>
public sealed class CodeStageTests : IDisposable
{
    private const string _reading = "The method is being read.";
    private const string _callA = "Interface.CallHook(\"A\");";
    private const string _callB = "Interface.CallHook(\"B\");";
    private const string _callC = "Interface.CallHook(\"C\");";

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    private readonly TempDirectory _temp = new();
    private readonly GameCodeService _code = new();
    private readonly GameAssemblyService _assemblies = new();
    private readonly MethodPreviewService _real;
    private readonly FakeMethodPreviewService _previews = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly List<IDisposable> _disposables = [];
    private int _projects;

    public CodeStageTests()
    {
        _real = new MethodPreviewService(_code);
        _previews.OnPreview = _real.PreviewAsync;
        _previews.OnWeave = _real.WeaveAsync;
        _previews.OnPreviewThrough = _real.PreviewThroughAsync;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MethodKey Heal => new(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal);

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

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    // The game is compiled for debugging: instruction 0 of Heal is the brace that opens the method, and its first statement starts at 1.
    private static SimpleHook Simple(string name, int order = 0, int index = 1) => CorpusGame.Simple(name, CorpusGame.Heal, index) with { Order = order, IndexBase = IndexBase.Original };

    private static ModifyHook Modify(string name, int order, int index, int remove, params InstructionData[] instructions) =>
        new(HookId.From(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, name), name, name, null, null, CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, "hash", false, null, null, order, null)
        {
            InjectionIndex = index,
            IndexBase = IndexBase.Original,
            RemoveCount = remove,
            Instructions = [.. instructions],
        };

    private static InstructionData Ins(string opCode) => new(opCode, OpType.None, null, false);

    private async Task<ProjectSession> OpenAsync(bool withOxideCore, params HookDefinition[] hooks)
    {
        var folder = _temp.Combine("game" + ++_projects);
        CorpusGame.Write(folder, withOxideCore);
        var project = new Project("Stages", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [.. hooks], [], [])])]);

        return await EditorCorpus.OpenAsync(_temp, project, "project" + _projects, Token);
    }

    private Task<ProjectSession> OpenAsync(params HookDefinition[] hooks) => OpenAsync(true, hooks);

    private EditorViewModel Shell(ProjectSession session)
    {
        var shell = new EditorViewModel(session, _dialogs, new FakeFilePickerService(), new FakeWindowService(), _assemblies, new FakePatchRunner(), code: _code, previews: _previews);
        _disposables.Add(shell);

        return shell;
    }

    private static async Task<HookEditorViewModel> OpenTabAsync(EditorViewModel shell, HookDefinition hook)
    {
        shell.OpenHookCommand.Execute(hook.Id);
        var editor = Assert.IsAssignableFrom<HookEditorViewModel>(shell.SelectedTab!.Content);
        await NavigationRig.WaitForReadyAsync(editor.OriginalCode!);
        await SettleAsync(editor.OriginalCode!);

        return editor;
    }

    private static async Task SettleAsync(MethodCodeViewModel pane)
    {
        await pane.PreviewWork.WaitAsync(_timeout, Token);
        await pane.WeaveWork.WaitAsync(_timeout, Token);
        await pane.ChangeWork.WaitAsync(_timeout, Token);
    }

    private static async Task<MethodCodeViewModel> PaneAsync(EditorViewModel shell, HookDefinition hook, CodeStage stage)
    {
        var pane = (await OpenTabAsync(shell, hook)).OriginalCode!;
        pane.Stage = stage;
        await SettleAsync(pane);

        return pane;
    }

    private static (int Index, IndexBase Base) PlaceOf(ProjectSession session, HookDefinition hook) => HookEdits.Find(session.Project, hook.Id)!.Value.Hook switch
    {
        SimpleHook simple => (simple.InjectionIndex, simple.IndexBase),
        ModifyHook modify => (modify.InjectionIndex, modify.IndexBase),
        _ => default,
    };

    private static void Edit<T>(ProjectSession session, HookId id, Func<T, T> edit)
        where T : HookDefinition =>
        session.Apply("edit", project => project with
        {
            Layers =
            [
                .. project.Layers.Select(layer => layer with
                {
                    Manifests = [.. layer.Manifests.Select(manifest => manifest with { Hooks = [.. manifest.Hooks.Select(hook => hook.Id == id ? edit((T)hook) : hook)] })],
                }),
            ],
        });

    private static int LineOf(string text, string part)
    {
        var line = Array.FindIndex(text.Split('\n'), each => each.Contains(part, StringComparison.Ordinal)) + 1;
        Assert.True(line > 0, $"'{part}' is not in:\n{text}");

        return line;
    }

    private static string[] Marked(IEnumerable<CodeLine> lines) => [.. lines.Where(static line => line.Kind == CodeLineKind.OwnHook).Select(static line => line.Text.Trim())];

    private static DecompiledMethod Rewritten(DecompiledMethod code, string from, string to, string? noMapReason = null)
    {
        ImmutableArray<int> offsets = [.. Enumerable.Range(0, code.InstructionCount).Select(i => code.IlOffsetOf(i)!.Value)];
        Assert.Contains(from, code.Text, StringComparison.Ordinal);

        return new DecompiledMethod(code.Text.Replace(from, to, StringComparison.Ordinal), code.Statements, code.UnmappedStatements, offsets, offsets[^1] + 1, noMapReason);
    }

    private static void AssertPlainCode(string text, IEnumerable<CodeLine> lines)
    {
        Assert.Equal(text.Split('\n'), lines.Select(static line => line.Text));
        Assert.All(lines, static line => Assert.Equal((CodeLineKind.Game, false), (line.Kind, line.IsStruck)));
    }

    private static void AssertPlainListing(MethodListingViewModel il)
    {
        Assert.Equal(il.Rows, il.Lines);
        Assert.All(il.Lines, static row => Assert.Equal(IlRowKind.Game, row.Kind));
    }

    private static void AssertPicksNothing(MethodCodeViewModel pane, int line, int row)
    {
        var offers = new[] { pane.LineOffer, pane.RowOffer, pane.OfferForLine(line), pane.OfferForRow(row) };
        Assert.All(offers, offer => Assert.False(offer is { IsAvailable: true }));
        Assert.False(pane.HookAtSelectionCommand.CanExecute(null));
        Assert.Null(pane.HookHereNote);
        pane.HookAtLineCommand.Execute(line);
        pane.HookAtSelectionCommand.Execute(null);
    }

    // ------------------------------------------------------------------------------------------------------------------------ the switch

    [Fact]
    public Task The_tab_of_a_hook_has_the_choice_and_starts_with_Combined_and_the_tab_of_a_method_has_none() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B");
        var shell = Shell(await OpenAsync(own));

        var pane = (await OpenTabAsync(shell, own)).OriginalCode!;
        Assert.True(pane.HasStages);
        Assert.Equal(CodeStage.Combined, pane.Stage);
        Assert.Null(pane.StageMessage);
        Assert.Null(pane.After);

        shell.OpenMethodCommand.Execute(Heal);
        var method = Assert.IsType<MethodCodeViewModel>(shell.SelectedTab!.Content);
        await NavigationRig.WaitForReadyAsync(method);
        Assert.False(method.HasStages);
    });

    [Fact]
    public Task The_choice_is_kept_for_each_tab() => UiThread.RunAsync(async () =>
    {
        var first = Simple("A");
        var second = Simple("B", order: 1);
        var shell = Shell(await OpenAsync(first, second));

        var one = await PaneAsync(shell, first, CodeStage.Before);
        var two = (await OpenTabAsync(shell, second)).OriginalCode!;
        Assert.Equal(CodeStage.Combined, two.Stage);
        two.Stage = CodeStage.After;
        await SettleAsync(two);

        Assert.Same(one, (await OpenTabAsync(shell, first)).OriginalCode);
        Assert.Equal((CodeStage.Before, CodeStage.After), (one.Stage, two.Stage));
    });

    // ------------------------------------------------------------------------------------------------------------------------ Before

    [Fact]
    public Task Before_without_earlier_hooks_is_the_game_code_with_nothing_drawn_and_the_place_of_the_hook() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B");
        var later = Simple("C", order: 1);
        var shell = Shell(await OpenAsync(own, later));
        var pane = (await OpenTabAsync(shell, own)).OriginalCode!;
        var (line, row) = (pane.InjectionLine, pane.Il.InjectionIndex);
        Assert.Contains(pane.CodeLines, static each => each.Kind == CodeLineKind.OwnHook);

        pane.Stage = CodeStage.Before;
        await SettleAsync(pane);

        Assert.Null(pane.StageMessage);
        Assert.Null(pane.After);
        AssertPlainCode(pane.Text, pane.CodeLines);
        AssertPlainListing(pane.Il);
        Assert.DoesNotContain("CallHook", pane.Text, StringComparison.Ordinal);
        Assert.Equal((line, row), (pane.InjectionLine, pane.Il.InjectionIndex));
        Assert.NotNull(line);
        Assert.NotNull(row);
        Assert.Equal("Before this hook: the game's code", pane.StateText);

        pane.Stage = CodeStage.Combined;
        Assert.Contains(pane.CodeLines, static each => each.Kind == CodeLineKind.OwnHook);
        Assert.Contains(pane.Il.Lines, static each => each.Kind != IlRowKind.Game);
    });

    [Fact]
    public Task Before_has_the_earlier_hooks_and_neither_this_one_nor_a_later_one() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B", order: 1);
        var shell = Shell(await OpenAsync(Simple("A"), own, Simple("C", order: 2)));

        var pane = await PaneAsync(shell, own, CodeStage.Before);

        Assert.Null(pane.StageMessage);
        Assert.Contains(_callA, pane.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"B\"", pane.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"C\"", pane.Text, StringComparison.Ordinal);
        AssertPlainCode(pane.Text, pane.CodeLines);
        AssertPlainListing(pane.Il);

        // The rows are those an index of a Modified hook counts.
        Assert.Equal(pane.Preview!.Rows.Length, pane.Il.Rows.Length);
        Assert.Equal("Before this hook: 1 earlier hook applied", pane.StateText);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task A_pick_in_Before_stores_what_the_same_pick_in_Combined_stores(bool earlier, bool byRow) => UiThread.RunAsync(async () =>
    {
        var own = Simple("B", order: 1);
        HookDefinition[] hooks = earlier ? [Simple("A"), own] : [own];

        var stored = new List<(int, IndexBase)>();
        var offered = new List<string>();
        foreach (var stage in new[] { CodeStage.Combined, CodeStage.Before })
        {
            var session = await OpenAsync(hooks);
            var shell = Shell(session);
            var pane = await PaneAsync(shell, own, stage);

            // The same offers and refusals, at every line and row.
            var offers = Enumerable.Range(1, pane.LineCount).Select(pane.OfferForLine).Concat(Enumerable.Range(0, pane.Il.Rows.Length).Select(pane.OfferForRow));
            offered.Add(string.Join('\n', offers.Select(static offer => $"{offer.IsAvailable} {offer.Text} {offer.Reason} {offer.Row}")));

            var line = LineOf(pane.Text, "return ");
            var offer = byRow ? pane.OfferForRow(pane.Decompiled!.StatementAtLine(line)!.EntryInstruction!.Value) : pane.OfferForLine(line);
            Assert.True(offer.IsAvailable, offer.Reason);
            pane.PickCommand.Execute(offer);
            await (pane.PickCommand.ExecutionTask ?? Task.CompletedTask).WaitAsync(_timeout, Token);
            await SettleAsync(pane);

            stored.Add(PlaceOf(session, own));
            Assert.Equal(stage, pane.Stage);
            Assert.Equal(pane.Decompiled!.StatementAtLine(line)!.EntryInstruction, pane.Il.InjectionIndex);
            Assert.Equal(line, pane.InjectionLine);
        }

        Assert.Equal(offered[0], offered[1]);
        Assert.Equal(stored[0], stored[1]);
        Assert.NotEqual(1, stored[0].Item1);
    });

    [Fact]
    public Task The_arrows_move_the_highlight_in_Before() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B");
        var shell = Shell(await OpenAsync(own));
        var editor = await OpenTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        pane.Stage = CodeStage.Before;
        var (line, row) = (pane.InjectionLine, pane.Il.InjectionIndex);

        editor.Where.NextCommand.Execute(null);
        await SettleAsync(pane);

        Assert.NotEqual(line, pane.InjectionLine);
        Assert.NotEqual(row, pane.Il.InjectionIndex);
        AssertPlainCode(pane.Text, pane.CodeLines);
    });

    [Fact]
    public Task Before_is_not_shown_while_the_earlier_hooks_are_applied_nor_when_they_cannot_be() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B", order: 1);
        var shell = Shell(await OpenAsync(Simple("A"), own));
        var gate = new TaskCompletionSource();
        _previews.OnPreview = async (of, folder, method, hook, token) =>
        {
            await gate.Task;

            return new PreviewedMethod(null, null, "The method could not be woven.");
        };
        shell.OpenHookCommand.Execute(own.Id);
        var pane = Assert.IsAssignableFrom<HookEditorViewModel>(shell.SelectedTab!.Content).OriginalCode!;
        await NavigationRig.WaitForReadyAsync(pane);

        foreach (var stage in new[] { CodeStage.Before, CodeStage.After })
        {
            pane.Stage = stage;
            Assert.Equal(_reading, pane.StageMessage);
            Assert.Null(pane.After);
        }

        gate.SetResult();
        await SettleAsync(pane);

        Assert.Equal("After is not shown: The method could not be woven.", pane.StageMessage);
        Assert.Null(pane.After);
        pane.Stage = CodeStage.Before;
        Assert.Equal("Before is not shown: The method could not be woven.", pane.StageMessage);
        AssertPicksNothing(pane, LineOf(pane.Text, "return "), 1);
        Assert.Equal((1, IndexBase.Original), PlaceOf(shell.Session, own));

        // Combined keeps the game's own method, with the reason.
        pane.Stage = CodeStage.Combined;
        Assert.Null(pane.StageMessage);
        Assert.Contains("The method could not be woven.", pane.Message, StringComparison.Ordinal);
    });

    [Fact]
    public Task Without_Oxide_Core_neither_view_shows_a_method_that_lacks_a_hook() => UiThread.RunAsync(async () =>
    {
        var own = Modify("B", 1, 1, 0, Ins("nop"));
        var shell = Shell(await OpenAsync(false, Simple("A"), own));

        var pane = await PaneAsync(shell, own, CodeStage.Before);
        Assert.StartsWith("Before is not shown: the earlier hook A cannot be applied", pane.StageMessage, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', pane.StageMessage!);

        pane.Stage = CodeStage.After;
        await SettleAsync(pane);
        Assert.StartsWith("After is not shown: the earlier hook A cannot be applied", pane.StageMessage, StringComparison.Ordinal);
        Assert.Null(pane.After);
    });

    [Fact]
    public Task Without_Oxide_Core_a_hook_that_needs_it_has_no_After_and_the_game_code_is_still_Before() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B");
        var shell = Shell(await OpenAsync(false, own));

        var pane = await PaneAsync(shell, own, CodeStage.Before);
        Assert.Null(pane.StageMessage);
        AssertPlainCode(pane.Text, pane.CodeLines);

        pane.Stage = CodeStage.After;
        await SettleAsync(pane);
        Assert.StartsWith("After is not shown: this hook does not apply (", pane.StageMessage, StringComparison.Ordinal);
        Assert.Null(pane.After);
    });

    // ------------------------------------------------------------------------------------------------------------------------ After

    [Fact]
    public Task After_has_the_earlier_hooks_and_this_one_with_what_this_one_added_marked_and_nothing_to_pick() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B", order: 1);
        var session = await OpenAsync(Simple("A"), own, Simple("C", order: 2));
        var shell = Shell(session);
        var pane = (await OpenTabAsync(shell, own)).OriginalCode!;
        var line = LineOf(pane.Text, "return ");
        pane.SelectLineCommand.Execute(line);
        Assert.True(pane.LineOffer!.IsAvailable);

        pane.Stage = CodeStage.After;
        await SettleAsync(pane);

        Assert.Null(pane.StageMessage);
        var after = Assert.IsType<AfterHookViewModel>(pane.After);
        Assert.Contains(_callA, after.Text, StringComparison.Ordinal);
        Assert.Contains(_callB, after.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(_callC, after.Text, StringComparison.Ordinal);
        Assert.Equal(after.Text.Split('\n'), after.CodeLines.Select(static each => each.Text));
        Assert.Equal([_callB], Marked(after.CodeLines));
        Assert.All(after.CodeLines, static each => Assert.NotEqual(CodeLineKind.HookHeader, each.Kind));
        Assert.Null(after.Message);
        Assert.Null(pane.SkipNote);
        Assert.Null(pane.ChangeNote);

        // Exactly the rows the hook inserted.
        var through = await _real.PreviewThroughAsync(session, session.ResolveFolder(session.Project.TargetDirectory), Heal, own.Id, Token);
        var inserted = through.Preview!.Rows.Where(row => row.Hook == own.Id).Select(static row => row.Instruction.Index).ToArray();
        Assert.NotEmpty(inserted);
        Assert.Equal(through.Preview.Rows.Length, after.Il.Rows.Length);
        Assert.Equal(after.Il.Rows, after.Il.Lines);
        Assert.Equal(inserted, after.Il.Lines.Where(static row => row.Kind == IlRowKind.OwnHook).Select(static row => row.Index));
        Assert.All(after.Il.Lines, static row => Assert.Contains(row.Kind, new[] { IlRowKind.Game, IlRowKind.OwnHook }));
        Assert.Null(after.Il.InjectionIndex);
        Assert.Equal("After this hook, with 1 earlier hook · later hooks not included", pane.StateText);

        // A line and an instruction select each other.
        after.SelectLineCommand.Execute(LineOf(after.Text, _callB));
        Assert.Equal(LineOf(after.Text, _callB), after.SelectedLine);
        Assert.Equal(inserted[0], after.HighlightedIlIndexes!.Value.From);
        after.SelectLineCommand.Execute(0);
        after.SelectIlRowCommand.Execute(after.Il.Rows[inserted[^1]]);
        Assert.Equal(LineOf(after.Text, _callB), after.SelectedLine);

        AssertPicksNothing(pane, line, 1);
        Assert.Equal((1, IndexBase.Original), PlaceOf(session, own));
        Assert.Equal(2 + 1, session.Project.Layers[0].Manifests[0].Hooks.Length);
        Assert.False(session.CanUndo);

        pane.Stage = CodeStage.Combined;
        Assert.Null(pane.After);
        Assert.True(pane.LineOffer!.IsAvailable);
    });

    [Fact]
    public Task After_follows_the_hook_and_never_shows_an_old_one() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B");
        var session = await OpenAsync(own);
        var shell = Shell(session);
        var editor = await OpenTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        pane.Stage = CodeStage.After;
        await SettleAsync(pane);
        var first = pane.After!;
        Assert.True(LineOf(first.Text, _callB) < LineOf(first.Text, "Health += amount"));

        // Where.
        var gate = new TaskCompletionSource();
        _previews.OnPreviewThrough = async (of, folder, method, hook, token) =>
        {
            var made = _real.PreviewThroughAsync(of, folder, method, hook, token);
            await gate.Task;

            return await made;
        };
        editor.Where.NextCommand.Execute(null);
        Assert.Equal(_reading, pane.StageMessage);
        Assert.Null(pane.After);
        gate.SetResult();
        await SettleAsync(pane);

        Assert.Null(pane.StageMessage);
        Assert.True(LineOf(pane.After!.Text, _callB) > LineOf(pane.After.Text, "Health += amount"));
        Assert.Equal([_callB], Marked(pane.After.CodeLines));

        // What the hook is.
        _previews.OnPreviewThrough = _real.PreviewThroughAsync;
        Edit<SimpleHook>(session, own.Id, static hook => hook with { HookName = "Renamed" });
        await SettleAsync(pane);
        Assert.Contains("Interface.CallHook(\"Renamed\");", pane.After!.Text, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_flagged_or_switched_off_hook_is_still_shown_in_After_with_a_note() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B");
        var session = await OpenAsync(own);
        var shell = Shell(session);
        var pane = await PaneAsync(shell, own, CodeStage.After);

        foreach (var (edit, note) in new (Func<SimpleHook, SimpleHook>, string)[]
        {
            (static hook => hook with { Flagged = true }, "Patching skips this hook: it is flagged."),
            (static hook => hook with { Flagged = false, Disabled = true }, "Patching skips this hook: it is switched off."),
            (static hook => hook with { Flagged = true }, "Patching skips this hook: it is flagged and switched off."),
        })
        {
            Edit(session, own.Id, edit);
            await SettleAsync(pane);
            Assert.Null(pane.StageMessage);
            Assert.Equal([_callB], Marked(pane.After!.CodeLines));
            Assert.Equal(note, pane.SkipNote);
        }

        pane.Stage = CodeStage.Combined;
        Assert.Null(pane.SkipNote);
    });

    [Fact]
    public Task A_hook_that_does_not_apply_has_no_After_and_says_why() => UiThread.RunAsync(async () =>
    {
        var own = Modify("B", 0, 1, 100);
        var shell = Shell(await OpenAsync(own));

        var pane = await PaneAsync(shell, own, CodeStage.After);

        Assert.StartsWith("After is not shown: this hook does not apply (", pane.StageMessage, StringComparison.Ordinal);
        Assert.EndsWith(").", pane.StageMessage, StringComparison.Ordinal);
        Assert.Null(pane.After);

        pane.Stage = CodeStage.Before;
        Assert.Null(pane.StageMessage);
        AssertPlainCode(pane.Text, pane.CodeLines);
    });

    [Fact]
    public Task A_failed_preview_with_the_hook_says_why() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B");
        var shell = Shell(await OpenAsync(own));
        _previews.OnPreviewThrough = static (_, _, _, _, _) => ValueTask.FromResult(new PreviewedMethod(null, null, "The patched method\r\ncould not be read back."));

        var pane = await PaneAsync(shell, own, CodeStage.After);

        Assert.Equal("After is not shown: The patched method could not be read back.", pane.StageMessage);
        Assert.Null(pane.After);
    });

    [Fact]
    public Task A_statement_the_hook_changes_is_marked_as_Combined_draws_it() => UiThread.RunAsync(async () =>
    {
        // "Health += 5": the statement has instructions of the game and of the hook, and it reads differently with it.
        var own = Modify("Five", 0, 4, 1, Ins("ldc_i4_5"));
        var shell = Shell(await OpenAsync(own));

        var pane = await PaneAsync(shell, own, CodeStage.After);

        var after = pane.After!;
        Assert.Equal(["Health += 5;"], Marked(after.CodeLines));
        Assert.Null(after.Message);
    });

    [Fact]
    public Task Lines_that_are_not_certainly_the_hooks_are_not_marked_and_the_IL_still_marks_its_rows() => UiThread.RunAsync(async () =>
    {
        // ldarg.1 for ldarg.1: the statement has instructions of the game and of the hook, and reads as before.
        var own = Modify("Same", 0, 4, 1, Ins("ldarg_1"));
        var shell = Shell(await OpenAsync(own));

        var pane = await PaneAsync(shell, own, CodeStage.After);

        var after = pane.After!;
        Assert.Empty(Marked(after.CodeLines));
        Assert.Equal("No line of the C# is certainly this hook's; the IL marks what it added.", after.Message);
        Assert.Equal(["ldarg_1"], after.Il.Lines.Where(static row => row.Kind == IlRowKind.OwnHook).Select(static row => row.OpCode));
    });

    [Fact]
    public Task In_a_block_only_the_lines_of_a_statement_with_an_inserted_instruction_are_marked() => UiThread.RunAsync(async () =>
    {
        var own = Modify("Five", 0, 4, 1, Ins("ldc_i4_5"));
        var shell = Shell(await OpenAsync(own));

        // With the hook the decompiler writes another statement differently too, one the hook has no instruction in: the change is told as one block.
        _previews.OnPreviewThrough = async (of, folder, method, hook, token) =>
        {
            var made = await _real.PreviewThroughAsync(of, folder, method, hook, token);

            return made with { Code = Rewritten(made.Code!, "return Health;", "return amount;") };
        };
        var pane = await PaneAsync(shell, own, CodeStage.Combined);
        Assert.Equal(["Health += 5;", "return amount;"], pane.CodeLines.Where(static line => line is { Kind: CodeLineKind.OwnHook, SourceLine: null }).Select(static line => line.Text.Trim()));

        pane.Stage = CodeStage.After;
        await SettleAsync(pane);

        Assert.Contains("return amount;", pane.After!.Text, StringComparison.Ordinal);
        Assert.Equal(["Health += 5;"], Marked(pane.After.CodeLines));
    });

    // ------------------------------------------------------------------------------------------------------------------------ picks of an IL hook

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task An_IL_hook_stores_the_same_from_a_pick_in_Before_as_from_one_in_Combined(bool replace) => UiThread.RunAsync(async () =>
    {
        // Its index counts the method with the hook before it.
        var own = Modify("B", 1, 0, 1, Ins("nop")) with { IndexBase = IndexBase.Modified };

        var stored = new List<(int, IndexBase, int, string)>();
        foreach (var stage in new[] { CodeStage.Combined, CodeStage.Before })
        {
            var session = await OpenAsync(Simple("A"), own);
            var shell = Shell(session);
            var editor = Assert.IsType<ModifyHookEditorViewModel>(await OpenTabAsync(shell, own));
            var pane = editor.OriginalCode!;
            pane.Stage = stage;
            await SettleAsync(pane);

            var row = pane.Il.Rows.First(static each => each.OpCode == "add").Index;
            pane.SelectIlRowCommand.Execute(pane.Il.Rows[row]);
            var offer = Assert.IsType<PickOffer>(replace ? pane.ReplaceOffer : pane.RowOffer);
            Assert.True(offer.IsAvailable, offer.Reason);
            await (replace ? editor.ReplaceCommand : pane.PickCommand).ExecuteAsync(offer).WaitAsync(_timeout, Token);
            if (editor.ReplaceQuestion is not null)
            {
                await editor.ConfirmReplaceCommand.ExecuteAsync(null).WaitAsync(_timeout, Token);
            }

            await SettleAsync(pane);

            var hook = (ModifyHook)HookEdits.Find(session.Project, own.Id)!.Value.Hook;
            Assert.Equal((row, IndexBase.Modified), (hook.InjectionIndex, hook.IndexBase));
            stored.Add((hook.InjectionIndex, hook.IndexBase, hook.RemoveCount, string.Join(' ', hook.Instructions.Select(static each => each.OpCode))));
            Assert.Equal(stage, pane.Stage);
        }

        Assert.Equal(stored[0], stored[1]);
        Assert.Equal(replace ? "add" : "nop", stored[0].Item4);
    });

    // ------------------------------------------------------------------------------------------------------------------------ Where

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Where_names_the_button_only_in_a_view_that_has_it(bool il) => UiThread.RunAsync(async () =>
    {
        const string button = "Move hook here";
        HookDefinition own = il ? Modify("B", 0, 1, 1, Ins("nop")) : Simple("B");
        var shell = Shell(await OpenAsync(own));
        var editor = await OpenTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        Assert.Contains(button, editor.Where.Note, StringComparison.Ordinal);

        pane.Stage = CodeStage.After;
        Assert.DoesNotContain(button, editor.Where.Note, StringComparison.Ordinal);
        Assert.Contains("Use the arrows", editor.Where.Note, StringComparison.Ordinal);
        await SettleAsync(pane);
        Assert.DoesNotContain(button, editor.Where.Note, StringComparison.Ordinal);

        pane.Stage = CodeStage.Before;
        Assert.Contains(button, editor.Where.Note, StringComparison.Ordinal);
    });

    [Fact]
    public Task Where_does_not_name_the_button_where_Before_is_not_shown() => UiThread.RunAsync(async () =>
    {
        var own = Modify("B", 1, 1, 0, Ins("nop"));
        var shell = Shell(await OpenAsync(false, Simple("A"), own));
        var editor = await OpenTabAsync(shell, own);
        var pane = editor.OriginalCode!;

        pane.Stage = CodeStage.Before;
        await SettleAsync(pane);

        Assert.NotNull(pane.StageMessage);
        Assert.DoesNotContain("Move hook here", editor.Where.Note, StringComparison.Ordinal);
    });

    // ------------------------------------------------------------------------------------------------------------------------ the note of Combined

    [Fact]
    public Task A_hook_that_does_not_apply_is_promised_no_After_where_lines_cannot_be_matched() => UiThread.RunAsync(async () =>
    {
        // The lines of the method the earlier hook leaves cannot be matched to its instructions, as in an iterator.
        _previews.OnPreview = async (of, folder, method, hook, token) =>
        {
            var made = await _real.PreviewAsync(of, folder, method, hook, token);

            return made with { Code = Rewritten(made.Code!, "Health", "Health", "The method is an iterator.") };
        };
        var own = Modify("B", 1, 1, 100);
        var shell = Shell(await OpenAsync(Simple("A"), own));

        var pane = (await OpenTabAsync(shell, own)).OriginalCode!;

        Assert.Equal("Before and after are not shown: the hook does not apply.", pane.ChangeNote);
    });

    [Fact]
    public Task The_note_of_Combined_says_that_After_shows_the_result() => UiThread.RunAsync(async () =>
    {
        // ldarg.1 for ldarg.1: the method reads the same.
        var own = Modify("Same", 0, 4, 1, Ins("ldarg_1"));
        var shell = Shell(await OpenAsync(own));
        var pane = (await OpenTabAsync(shell, own)).OriginalCode!;

        Assert.Equal("Before and after are not shown: the method reads the same with this hook. After shows the result.", pane.ChangeNote);

        pane.Stage = CodeStage.Before;
        Assert.Null(pane.ChangeNote);
        pane.Stage = CodeStage.After;
        await SettleAsync(pane);
        Assert.Null(pane.ChangeNote);
        Assert.NotNull(pane.After);
    });
}
