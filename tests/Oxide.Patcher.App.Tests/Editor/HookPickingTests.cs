using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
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
/// Picking the line or the instruction a hook goes to, and what a pick or a typed number is stored as when earlier hooks change the method.
/// </summary>
public sealed class HookPickingTests : IDisposable
{
    private const string _moveHere = "Move this hook here";
    private const string _addHere = "Add a hook here";
    private const string _header = "The method header, not a statement";
    private const string _brace = "A brace, not a statement";
    private const string _insideA = "Inside the code of A";
    private const string _reading = "The method is being read.";
    private const string _retype = "The code changed since this number was typed; type it again";
    private const string _here = "The hook is here already.";
    private const string _notCounted = "The earlier hooks cannot be applied, so the picked instruction cannot be counted after them.";
    private const string _byLineHint = " Use the arrows, or Move hook here on a code line or IL row.";
    private const string _byNumberHint = " Use the arrows, click the number to type it, or Move hook here on a code line or IL row.";
    private const string _return = "return Health";
    private const string _add = "Health += amount";

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    private readonly TempDirectory _temp = new();
    private readonly GameCodeService _code = new();
    private readonly GameAssemblyService _assemblies = new();
    private readonly MethodPreviewService _real;
    private readonly FakeMethodPreviewService _previews = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly List<IDisposable> _disposables = [];

    public HookPickingTests()
    {
        _real = new MethodPreviewService(_code);
        _previews.OnPreview = _real.PreviewAsync;
        _previews.OnWeave = _real.WeaveAsync;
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
    private static SimpleHook Simple(string name, int order = 0, int index = 1, IndexBase indexBase = IndexBase.Original) =>
        CorpusGame.Simple(name, CorpusGame.Heal, index) with { Order = order, IndexBase = indexBase };

    private static ModifyHook Modify(string name, int order = 0, int index = 1, IndexBase indexBase = IndexBase.Original, params InstructionData[] instructions) =>
        new(HookId.From(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, name), name, name, null, null, CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, "hash", false, null, null, order, null)
        {
            InjectionIndex = index,
            IndexBase = indexBase,
            Instructions = [.. instructions],
        };

    private static InstructionData Nop { get; } = new("nop", OpType.None, null, false);

    private async Task<ProjectSession> OpenAsync(params HookDefinition[] hooks)
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        var project = new Project("Picking", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [.. hooks], [], [])])]);

        return await EditorCorpus.OpenAsync(_temp, project, "project", Token);
    }

    private EditorViewModel Shell(ProjectSession session)
    {
        var shell = new EditorViewModel(session, _dialogs, new FakeFilePickerService(), new FakeWindowService(), _assemblies, new FakePatchRunner(), code: _code, previews: _previews);
        _disposables.Add(shell);

        return shell;
    }

    /// <summary>
    /// Opens the tab of a hook in a shell and waits for its code with the earlier hooks.
    /// </summary>
    private static async Task<HookEditorViewModel> OpenTabAsync(EditorViewModel shell, HookDefinition hook)
    {
        shell.OpenHookCommand.Execute(hook.Id);
        var editor = Assert.IsAssignableFrom<HookEditorViewModel>(shell.SelectedTab!.Content);
        await SettleAsync(editor.OriginalCode!);

        return editor;
    }

    private static async Task<MethodCodeViewModel> OpenMethodAsync(EditorViewModel shell)
    {
        shell.OpenMethodCommand.Execute(Heal);
        var pane = Assert.IsType<MethodCodeViewModel>(shell.SelectedTab!.Content);
        await SettleAsync(pane);

        return pane;
    }

    private static async Task SettleAsync(MethodCodeViewModel pane)
    {
        await NavigationRig.WaitForReadyAsync(pane);
        await pane.PreviewWork.WaitAsync(_timeout, Token);
        await pane.WeaveWork.WaitAsync(_timeout, Token);
    }

    // Holds the making of every body with earlier hooks until the source is set.
    private TaskCompletionSource HoldPreview()
    {
        var gate = new TaskCompletionSource();
        _previews.OnPreview = async (of, folder, method, hook, token) =>
        {
            await gate.Task;

            return await _real.PreviewAsync(of, folder, method, hook, token);
        };

        return gate;
    }

    private static async Task PickAsync(MethodCodeViewModel pane, PickOffer? offer)
    {
        pane.PickCommand.Execute(offer);
        await (pane.PickCommand.ExecutionTask ?? Task.CompletedTask).WaitAsync(_timeout, Token);
    }

    private static HookDefinition HookOf(ProjectSession session, HookDefinition hook) => HookEdits.Find(session.Project, hook.Id)!.Value.Hook;

    private static (int Index, IndexBase Base) PlaceOf(ProjectSession session, HookDefinition hook) => PlaceOf(HookOf(session, hook));

    private static (int Index, IndexBase Base) PlaceOf(HookDefinition hook) => hook switch
    {
        SimpleHook simple => (simple.InjectionIndex, simple.IndexBase),
        ModifyHook modify => (modify.InjectionIndex, modify.IndexBase),
        _ => ((InitOxideHook)hook).InjectionIndex is var index ? (index, ((InitOxideHook)hook).IndexBase) : default,
    };

    private static HookDefinition[] Hooks(ProjectSession session) => [.. session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks)];

    private static int LineOf(MethodCodeViewModel pane, string part)
    {
        var line = Array.FindIndex(pane.Text.Split('\n'), text => text.Contains(part, StringComparison.Ordinal)) + 1;
        Assert.True(line > 0, $"'{part}' is not in:\n{pane.Text}");

        return line;
    }

    /// <summary>
    /// The instruction of the shown body the statement on a line starts with.
    /// </summary>
    private static int EntryOf(MethodCodeViewModel pane, string part) => pane.Decompiled!.StatementAtLine(LineOf(pane, part))!.EntryInstruction!.Value;

    private static int RowOf(MethodCodeViewModel pane, int original) => pane.Preview!.Rows.Single(row => row.OriginalIndex == original).Instruction.Index;

    private static int GameNumber(MethodCodeViewModel pane, int row) => pane.Preview!.Rows[row].OriginalIndex!.Value;

    private static int FirstRowOf(MethodCodeViewModel pane, HookDefinition hook) => pane.Preview!.Rows.First(row => row.Hook == hook.Id).Instruction.Index;

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 3000 && !condition(); i++)
        {
            await Task.Delay(10, Token);
        }

        Assert.True(condition());
    }

    private static void AssertRefused(string reason, PickOffer offer)
    {
        Assert.Equal((false, reason, (int?)null), (offer.IsAvailable, offer.Reason, offer.Row));
        Assert.Equal(reason, offer.Help);
    }

    // ------------------------------------------------------------------------------------------------------------------------ what a pick does

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Hook_here_in_a_hook_tab_moves_the_hook_and_in_a_method_tab_adds_one(bool byRow) => UiThread.RunAsync(async () =>
    {
        var own = Simple("B", order: 1);
        var session = await OpenAsync(Simple("A"), own);
        using var shell = Shell(session);
        PickOffer Offer(MethodCodeViewModel pane) => byRow ? pane.OfferForRow(EntryOf(pane, _return)) : pane.OfferForLine(LineOf(pane, _return));

        var editor = await OpenTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        var last = GameNumber(pane, EntryOf(pane, _return));
        var offer = Offer(pane);
        Assert.Equal((true, _moveHere, (string?)null, (int?)EntryOf(pane, _return)), (offer.IsAvailable, offer.Text, offer.Reason, offer.Row));
        await PickAsync(pane, offer);

        Assert.Equal((last, IndexBase.Original), PlaceOf(session, own));
        Assert.Equal(2, Hooks(session).Length);
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
        Assert.True(session.Redo());

        // The method's own tab has both hooks in it; what is picked there is hooked anew, counting the body they leave.
        var method = await OpenMethodAsync(shell);
        offer = Offer(method);
        Assert.Equal((true, _addHere), (offer.IsAvailable, offer.Text));
        await PickAsync(method, offer);
        await shell.HookThisMethodCommand.ExecutionTask!;

        Assert.Null(shell.Error);
        Assert.Equal(3, Hooks(session).Length);
        var added = Assert.Single(Hooks(session), hook => hook.Name is not ("A" or "B"));
        Assert.Equal((offer.Row!.Value, IndexBase.Modified), PlaceOf(added));
        Assert.Equal((last, IndexBase.Original), PlaceOf(session, own));
    });

    [Fact]
    public Task The_request_of_a_method_tab_carries_the_row_the_version_and_the_body() => UiThread.RunAsync(async () =>
    {
        var session = await OpenAsync(Simple("A"));
        var pane = MethodCodeViewModel.ForMethod(Heal, session, _code, _assemblies, _previews);
        _disposables.Add(pane);
        await pane.LoadCommand.ExecuteAsync(null);
        var asked = new List<HookRequestedEventArgs>();
        pane.HookRequested += (_, e) => asked.Add(e);

        await PickAsync(pane, pane.OfferForLine(LineOf(pane, _return)));
        var row = EntryOf(pane, _return);
        pane.Version = CodeVersion.Original;
        await PickAsync(pane, pane.OfferForLine(LineOf(pane, _return)));

        Assert.Equal([(row, CodeVersion.WithHooks), (EntryOf(pane, _return), CodeVersion.Original)], asked.Select(static e => (e.Row!.Value, e.Version)));
        Assert.All(asked, e => Assert.Equal((Heal, pane.Il.BodyHash), (e.Method, e.BodyHash)));
        Assert.NotNull(pane.Il.BodyHash);
    });

    [Fact]
    public Task A_row_an_earlier_hook_inserted_can_be_hooked_from_the_method_tab() => UiThread.RunAsync(async () =>
    {
        var earlier = Simple("A");
        var session = await OpenAsync(earlier);
        using var shell = Shell(session);
        var pane = await OpenMethodAsync(shell);
        var row = FirstRowOf(pane, earlier);

        var offer = pane.OfferForRow(row);
        Assert.Equal((true, "Add a hook before A"), (offer.IsAvailable, offer.Text));
        AssertRefused(_insideA, pane.OfferForRow(row + 1));
        await PickAsync(pane, offer);
        await shell.HookThisMethodCommand.ExecutionTask!;

        Assert.Null(shell.Error);
        Assert.Equal((row, IndexBase.Modified), PlaceOf(Assert.Single(Hooks(session), static hook => hook.Name != "A")));
    });

    // After a Modify hook the new one is a Modify hook too, which goes in front of any instruction.
    [Fact]
    public Task Behind_an_IL_hook_the_method_tab_offers_every_row() => UiThread.RunAsync(async () =>
    {
        var earlier = Modify("A", instructions: [Nop, Nop]);
        var session = await OpenAsync(earlier);
        using var shell = Shell(session);
        var pane = await OpenMethodAsync(shell);
        Assert.All(Enumerable.Range(0, pane.Il.Rows.Length), row => Assert.True(pane.OfferForRow(row).IsAvailable));
        var middle = EntryOf(pane, _add) + 1;

        await PickAsync(pane, pane.OfferForRow(middle));
        await shell.HookThisMethodCommand.ExecutionTask!;

        Assert.Null(shell.Error);
        var added = Assert.IsType<ModifyHook>(Assert.Single(Hooks(session), static hook => hook.Name != "A"));
        Assert.Equal((middle, IndexBase.Modified), PlaceOf(added));
    });

    [Fact]
    public Task The_base_follows_the_rule() => UiThread.RunAsync(async () =>
    {
        var earlier = Simple("A");
        var original = Simple("B", order: 1);
        var modified = Simple("C", order: 2, index: 0, indexBase: IndexBase.Modified);
        var session = await OpenAsync(earlier, original, modified);
        using var shell = Shell(session);

        var first = (await OpenTabAsync(shell, original)).OriginalCode!;
        var number = GameNumber(first, EntryOf(first, _return));
        await PickAsync(first, first.OfferForLine(LineOf(first, _return)));
        Assert.Equal((number, IndexBase.Original), PlaceOf(session, original));

        // The same pick in the game's own code.
        Assert.True(session.Undo());
        await SettleAsync(first);
        first.Version = CodeVersion.Original;
        await PickAsync(first, first.OfferForRow(number));
        Assert.Equal((number, IndexBase.Original), PlaceOf(session, original));

        // Before the code of A there is no number of the game.
        first.Version = CodeVersion.WithHooks;
        var row = FirstRowOf(first, earlier);
        await PickAsync(first, first.OfferForRow(row));
        Assert.Equal((row, IndexBase.Modified), PlaceOf(session, original));

        var second = (await OpenTabAsync(shell, modified)).OriginalCode!;
        await PickAsync(second, second.OfferForLine(LineOf(second, _return)));
        Assert.Equal((EntryOf(second, _return), IndexBase.Modified), PlaceOf(session, modified));

        // Picked in the game's own code it is the row where that instruction is now.
        Assert.True(session.Undo());
        await SettleAsync(second);
        second.Version = CodeVersion.Original;
        await PickAsync(second, second.OfferForRow(number));
        Assert.Equal((RowOf(second, number), IndexBase.Modified), PlaceOf(session, modified));
        Assert.NotEqual(number, RowOf(second, number));
    });

    [Fact]
    public Task A_new_hook_counts_the_game_method_until_a_hook_changes_it() => UiThread.RunAsync(async () =>
    {
        var session = await OpenAsync();
        using var shell = Shell(session);
        var pane = await OpenMethodAsync(shell);
        var number = EntryOf(pane, _return);

        await PickAsync(pane, pane.OfferForLine(LineOf(pane, _return)));
        await shell.HookThisMethodCommand.ExecutionTask!;

        Assert.Equal((number, IndexBase.Original), PlaceOf(Assert.Single(Hooks(session))));
    });

    [Fact]
    public Task An_instruction_an_earlier_hook_removes_is_refused_in_the_original() => UiThread.RunAsync(async () =>
    {
        var own = Modify("B", order: 1, index: 2);
        var session = await OpenAsync(Modify("A", index: 0) with { RemoveCount = 1 }, own);
        using var shell = Shell(session);
        var pane = (await OpenTabAsync(shell, own)).OriginalCode!;
        pane.Version = CodeVersion.Original;

        AssertRefused("An earlier hook removes this instruction.", pane.OfferForRow(0));
        Assert.True(pane.OfferForRow(1).IsAvailable);
    });

    // ------------------------------------------------------------------------------------------------------------------------ what is offered

    [Fact]
    public Task Reasons_are_said() => UiThread.RunAsync(async () =>
    {
        var earlier = Simple("A") with { ReturnBehavior = ReturnBehavior.ExitWhenValidType };
        var own = Simple("B", order: 1);
        var session = await OpenAsync(earlier, own);
        using var shell = Shell(session);
        var pane = (await OpenTabAsync(shell, own)).OriginalCode!;

        var opening = LineOf(pane, "{");
        AssertRefused(_header, pane.OfferForLine(1));
        AssertRefused(_header, pane.OfferForLine(opening - 1));
        AssertRefused(_brace, pane.OfferForLine(opening));
        AssertRefused(_brace, pane.OfferForLine(pane.Text.TrimEnd().Count(static c => c == '\n') + 1));
        AssertRefused(_insideA, pane.OfferForLine(LineOf(pane, "if (")));
        AssertRefused(_insideA, pane.OfferForRow(FirstRowOf(pane, earlier) + 1));
        AssertRefused(_here, pane.OfferForLine(LineOf(pane, _add)));
        var none = pane.OfferForLine(0);
        AssertRefused("Select a line or an instruction first.", none);
        Assert.False(pane.PickCommand.CanExecute(none));
        Assert.False(pane.PickCommand.CanExecute(null));

        pane.Version = CodeVersion.Original;
        Assert.Equal(4, LineOf(pane, _return));
        AssertRefused("Halfway through line 4", pane.OfferForRow(EntryOf(pane, _return) + 1));

        // A refused offer that is executed all the same does nothing.
        await PickAsync(pane, pane.OfferForLine(1));
        Assert.False(session.CanUndo);
    });

    [Fact]
    public Task The_first_line_of_an_earlier_hook_offers_Move_this_hook_to_before_A() => UiThread.RunAsync(async () =>
    {
        var earlier = Simple("A");
        var own = Simple("B", order: 1);
        var session = await OpenAsync(earlier, own);
        using var shell = Shell(session);
        var pane = (await OpenTabAsync(shell, own)).OriginalCode!;
        var row = FirstRowOf(pane, earlier);

        var byLine = pane.OfferForLine(LineOf(pane, "CallHook(\"A\""));
        var byRow = pane.OfferForRow(row);

        Assert.Equal((true, "Move this hook to before A", (string?)null, (int?)row), (byLine.IsAvailable, byLine.Text, byLine.Reason, byLine.Row));
        Assert.Equal((true, "Move this hook to before A", (int?)row), (byRow.IsAvailable, byRow.Text, byRow.Row));
        await PickAsync(pane, byLine);
        Assert.Equal((row, IndexBase.Modified), PlaceOf(session, own));
    });

    // Values of the statement are on the stack there.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task The_code_of_an_earlier_hook_in_the_middle_of_a_statement_is_no_place_for_a_Simple_hook(bool calls, bool ofMethod) => UiThread.RunAsync(async () =>
    {
        HookDefinition earlier = calls ? Simple("A", index: 3) : Modify("A", index: 3, instructions: [Nop, Nop]);
        var own = Simple("B", order: 1, index: 0);
        var il = Modify("C", order: 2);
        var session = ofMethod ? await OpenAsync(earlier, own) : await OpenAsync(earlier, own, il);
        using var shell = Shell(session);
        var pane = ofMethod ? await OpenMethodAsync(shell) : (await OpenTabAsync(shell, own)).OriginalCode!;
        var row = FirstRowOf(pane, earlier);
        Assert.Equal(2, GameNumber(pane, row - 1));

        var offer = pane.OfferForRow(row);
        Assert.False(offer.IsAvailable, offer.Text);
        Assert.Matches("^(Halfway through|In front of the start of) line [0-9]+$", offer.Reason);
        AssertRefused(_insideA, pane.OfferForRow(row + 1));

        // An IL hook goes anywhere.
        if (!ofMethod)
        {
            var other = (await OpenTabAsync(shell, il)).OriginalCode!;
            Assert.True(other.OfferForRow(FirstRowOf(other, earlier)).IsAvailable);
        }
    });

    [Fact]
    public Task The_code_of_an_earlier_IL_hook_at_the_start_of_a_statement_is_a_place() => UiThread.RunAsync(async () =>
    {
        var earlier = Modify("A", instructions: [Nop, Nop]);
        var own = Simple("B", order: 1, index: 0);
        var session = await OpenAsync(earlier, own);
        using var shell = Shell(session);
        var pane = (await OpenTabAsync(shell, own)).OriginalCode!;

        var offer = pane.OfferForRow(FirstRowOf(pane, earlier));

        Assert.Equal((true, "Move this hook to before A"), (offer.IsAvailable, offer.Text));
    });

    [Fact]
    public Task Every_IL_row_can_be_picked_for_an_IL_hook_and_only_statement_starts_for_a_Simple_one() => UiThread.RunAsync(async () =>
    {
        var simple = Simple("B", order: 1);
        var modify = Modify("C", order: 2);
        var session = await OpenAsync(Simple("A"), simple, modify);
        using var shell = Shell(session);

        var pane = (await OpenTabAsync(shell, modify)).OriginalCode!;
        var own = pane.Il.InjectionIndex;
        for (var row = 0; row < pane.Il.Rows.Length; row++)
        {
            Assert.Equal((row != own, row == own ? _here : null), (pane.OfferForRow(row).IsAvailable, pane.OfferForRow(row).Reason));
        }

        // In the middle of the code of A, and in the middle of a statement of the game.
        var inside = pane.Preview!.Rows.First(static row => row.Hook is not null).Instruction.Index + 1;
        await PickAsync(pane, pane.OfferForRow(inside));
        Assert.Equal((inside, IndexBase.Modified), PlaceOf(session, modify));
        var middle = EntryOf(pane, _return) + 1;
        await PickAsync(pane, pane.OfferForRow(middle));
        Assert.Equal((middle, IndexBase.Modified), PlaceOf(session, modify));

        var other = (await OpenTabAsync(shell, simple)).OriginalCode!;
        var starts = Enumerable.Range(1, other.LineCount).Select(line => other.Decompiled!.StatementAtLine(line)?.EntryInstruction).OfType<int>().ToHashSet();
        _ = starts.Remove(other.Il.InjectionIndex!.Value);
        Assert.NotEmpty(starts);
        Assert.Equal(starts.Order(), Enumerable.Range(0, other.Il.Rows.Length).Where(row => other.OfferForRow(row).IsAvailable));
    });

    [Fact]
    public Task The_selected_row_is_offered_as_it_is_and_the_selected_line_by_its_statement() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B", order: 1);
        var session = await OpenAsync(Simple("A"), own);
        using var shell = Shell(session);
        var pane = (await OpenTabAsync(shell, own)).OriginalCode!;
        var told = 0;
        pane.PickCommand.CanExecuteChanged += (_, _) => told++;

        pane.SelectLineCommand.Execute(LineOf(pane, _return));
        Assert.Equal(pane.OfferForLine(LineOf(pane, _return)), pane.LineOffer);
        Assert.True(pane.HookAtSelectionCommand.CanExecute(null));
        Assert.Null(pane.HookHereNote);

        // Of a row in the middle of the statement the line is selected too: the line can be picked, the row cannot.
        pane.SelectIlRowCommand.Execute(pane.Il.Rows[EntryOf(pane, _return) + 1]);
        Assert.Equal(LineOf(pane, _return), pane.SelectedLine);
        Assert.True(pane.LineOffer!.IsAvailable);
        AssertRefused($"Halfway through line {pane.SelectedLine}", pane.RowOffer!);
        Assert.Equal(pane.RowOffer!.Reason, pane.HookHereNote);
        Assert.False(pane.HookAtSelectionCommand.CanExecute(null));
        Assert.True(told > 0);
        Assert.False(session.CanUndo);

        // Ctrl+Enter in the code is on the line.
        pane.HookAtLineCommand.Execute(pane.SelectedLine);
        await pane.PickCommand.ExecutionTask!;
        Assert.Equal(GameNumber(pane, EntryOf(pane, _return)), PlaceOf(session, own).Index);

        // Where it is already is nothing to warn of.
        pane.SelectLineCommand.Execute(LineOf(pane, _return));
        AssertRefused(_here, pane.LineOffer!);
        Assert.Null(pane.HookHereNote);
    });

    // The user is at the header now: Ctrl+Enter there must not take the hook to the row before.
    [Fact]
    public Task The_header_of_a_hook_in_the_IL_is_no_place_and_ends_the_selection() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B", order: 1);
        var session = await OpenAsync(Simple("A"), own);
        using var shell = Shell(session);
        var pane = (await OpenTabAsync(shell, own)).OriginalCode!;
        pane.SelectIlRowCommand.Execute(pane.Il.Rows[EntryOf(pane, _return)]);
        Assert.True(pane.HookAtSelectionCommand.CanExecute(null));

        pane.SelectIlRowCommand.Execute(pane.Il.Lines.First(static row => row.Kind == IlRowKind.HookHeader));

        Assert.False(pane.HookAtSelectionCommand.CanExecute(null));
        Assert.Null(pane.RowOffer);
        Assert.Equal(0, pane.SelectedLine);
    });

    [Fact]
    public Task Without_the_code_an_IL_hook_can_still_go_to_any_row() => UiThread.RunAsync(async () =>
    {
        var own = Modify("B");
        var simple = Simple("C", order: 1);
        var session = await OpenAsync(own, simple);
        var broken = new FakeGameCodeService { OnDecompileAsync = static (_, _, _) => ValueTask.FromResult(new DecompileResult(DecompileOutcome.Failed, "The decompiler failed.", null)) };
        using var shell = new EditorViewModel(session, _dialogs, new FakeFilePickerService(), new FakeWindowService(), _assemblies, new FakePatchRunner(), code: broken);
        shell.OpenHookCommand.Execute(own.Id);
        var pane = ((HookEditorViewModel)shell.SelectedTab!.Content!).OriginalCode!;
        await WaitForAsync(() => pane.State == CodeViewState.Failed && pane.Il.State == MethodListingState.Ready);

        pane.SelectIlRowCommand.Execute(pane.Il.Rows[3]);
        Assert.True(pane.RowOffer!.IsAvailable);
        pane.HookAtSelectionCommand.Execute(null);
        await pane.PickCommand.ExecutionTask!;
        Assert.Equal((3, IndexBase.Original), PlaceOf(session, own));

        // Where the statements start is not known, so nothing is offered to a hook that goes in front of one.
        shell.OpenHookCommand.Execute(simple.Id);
        var other = ((HookEditorViewModel)shell.SelectedTab!.Content!).OriginalCode!;
        await WaitForAsync(() => other.State == CodeViewState.Failed && other.Il.State == MethodListingState.Ready);
        Assert.All(Enumerable.Range(0, other.Il.Rows.Length), row => Assert.False(other.OfferForRow(row).IsAvailable));
    });

    // ------------------------------------------------------------------------------------------------------------------------ what is out of date

    [Fact]
    public Task A_pick_of_a_body_that_changed_meanwhile_stores_nothing_and_reloads() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B");
        var session = await OpenAsync(own);
        using var shell = Shell(session);
        var pane = (await OpenTabAsync(shell, own)).OriginalCode!;
        var offer = pane.OfferForLine(LineOf(pane, _return));

        // A game update the application has not noticed: the statement is at another number now.
        CorpusGame.WriteUpdatedBuild(session.Project.TargetDirectory);
        await PickAsync(pane, offer);

        Assert.Equal((1, IndexBase.Original), PlaceOf(session, own));
        Assert.False(session.CanUndo);
        Assert.StartsWith("The hook was not moved: the game files changed", shell.Error, StringComparison.Ordinal);
        await SettleAsync(pane);
        Assert.Contains("Health++", pane.Text, StringComparison.Ordinal);

        // The offer of the old body is worth nothing after the reload either.
        await PickAsync(pane, offer);
        Assert.False(session.CanUndo);
        var now = pane.OfferForLine(LineOf(pane, _return));
        Assert.NotEqual(offer.Row, now.Row);
        await PickAsync(pane, now);
        Assert.Equal((now.Row!.Value, IndexBase.Original), PlaceOf(session, own));
        Assert.Null(shell.Error);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_pick_of_a_method_tab_whose_hooks_changed_meanwhile_makes_no_hook(bool whileItIsRead) => UiThread.RunAsync(async () =>
    {
        var earlier = Modify("A", instructions: Nop);
        var session = await OpenAsync(earlier);
        using var shell = Shell(session);
        var pane = await OpenMethodAsync(shell);
        var offer = pane.OfferForLine(LineOf(pane, _return));
        void Grow() => session.Apply("grow", project => HookEdits.UpdateModify(project, earlier.Id, static hook => hook with { Instructions = [Nop, Nop] }));

        if (whileItIsRead)
        {
            var asked = false;
            _previews.OnPreview = async (of, folder, method, before, token) =>
            {
                var previewed = await _real.PreviewAsync(of, folder, method, before, token);
                if (!asked)
                {
                    asked = true;
                    Grow();
                }

                return previewed;
            };
        }
        else
        {
            Grow();
            await SettleAsync(pane);
        }

        await PickAsync(pane, offer);
        await (shell.HookThisMethodCommand.ExecutionTask ?? Task.CompletedTask);

        Assert.Single(Hooks(session));
        Assert.Equal(whileItIsRead, shell.Error is not null);
    });

    // The body on screen is not the one the hooks make now: the row would be of another instruction.
    [Fact]
    public Task A_request_whose_body_is_not_the_one_the_hooks_make_is_refused() => UiThread.RunAsync(async () =>
    {
        var earlier = Modify("A", instructions: Nop);
        var session = await OpenAsync(earlier);
        using var shell = Shell(session);
        var pane = await OpenMethodAsync(shell);
        var shown = pane.Preview;
        session.Apply("grow", project => HookEdits.UpdateModify(project, earlier.Id, static hook => hook with { Instructions = [Nop, Nop] }));

        await shell.HookThisMethodCommand.ExecuteAsync(new HookRequestedEventArgs(Heal, 3, CodeVersion.WithHooks, pane.Il.BodyHash, shown));

        Assert.Single(Hooks(session));
        Assert.StartsWith("No hook was made: ", shell.Error, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_pick_while_the_preview_loads_is_not_offered() => UiThread.RunAsync(async () =>
    {
        var earlier = Simple("A");
        var own = Simple("B", order: 1);
        var session = await OpenAsync(earlier, own);
        using var shell = Shell(session);
        var pane = (await OpenTabAsync(shell, own)).OriginalCode!;
        var line = LineOf(pane, _return);
        var before = pane.OfferForLine(line);
        var gate = new TaskCompletionSource();
        _previews.OnPreview = async (of, folder, method, hook, token) =>
        {
            await gate.Task;

            return await _real.PreviewAsync(of, folder, method, hook, token);
        };

        session.Apply("rename", project => HookEdits.UpdateSimple(project, earlier.Id, static hook => hook with { HookName = "Renamed" }));

        AssertRefused(_reading, pane.OfferForLine(line));
        AssertRefused(_reading, pane.OfferForRow(before.Row!.Value));
        await PickAsync(pane, before);
        Assert.Equal((1, IndexBase.Original), PlaceOf(session, own));

        gate.SetResult();
        await SettleAsync(pane);
        Assert.True(pane.OfferForLine(line).IsAvailable);

        // Nor while the game's own method is read.
        pane.ReloadCommand.Execute(null);
        AssertRefused(_reading, pane.OfferForRow(before.Row!.Value));
        await SettleAsync(pane);
    });

    [Fact]
    public Task Without_the_earlier_hooks_only_a_hook_that_counts_the_game_is_offered_a_place() => UiThread.RunAsync(async () =>
    {
        var original = Modify("B", order: 1);
        var modified = Modify("C", order: 2, index: 9, indexBase: IndexBase.Modified);
        var session = await OpenAsync(Simple("A"), original, modified);
        _previews.OnPreview = static (_, _, _, _, _) => ValueTask.FromResult(new PreviewedMethod(null, null, "The method could not be woven."));
        using var shell = Shell(session);

        var first = (await OpenTabAsync(shell, original)).OriginalCode!;
        await PickAsync(first, first.OfferForRow(3));
        Assert.Equal((3, IndexBase.Original), PlaceOf(session, original));

        var second = (await OpenTabAsync(shell, modified)).OriginalCode!;
        AssertRefused(_notCounted, second.OfferForRow(3));

        var method = await OpenMethodAsync(shell);
        AssertRefused(_notCounted, method.OfferForLine(LineOf(method, _return)));
        method.SelectLineCommand.Execute(LineOf(method, _return));
        Assert.Equal(_notCounted, method.HookHereNote);
        Assert.False(method.HookHereCommand.CanExecute(null));
    });

    // ------------------------------------------------------------------------------------------------------------------------ what the card says

    [Fact]
    public Task Where_gives_both_numbers() => UiThread.RunAsync(async () =>
    {
        var earlier = Simple("A");
        var own = Simple("B", order: 1);
        var session = await OpenAsync(earlier, own);
        using var shell = Shell(session);
        var editor = await OpenTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        var row = RowOf(pane, 1);

        Assert.Equal($"Before this statement, at IL #{row} with earlier hooks (#1 in the original)." + _byLineHint, editor.Where.Note);
        pane.Version = CodeVersion.Original;
        Assert.Equal($"Before this statement, at IL #{row} with earlier hooks (#1 in the original)." + _byLineHint, editor.Where.Note);

        // A place that the game method does not have has one number.
        pane.Version = CodeVersion.WithHooks;
        var first = FirstRowOf(pane, earlier);
        await PickAsync(pane, pane.OfferForRow(first));
        Assert.Equal($"Before this statement, at IL #{first} with earlier hooks (before the code of A)." + _byLineHint, editor.Where.Note);
    });

    [Fact]
    public Task Where_of_an_IL_hook_gives_both_numbers() => UiThread.RunAsync(async () =>
    {
        var earlier = Simple("A");
        var own = Modify("B", order: 1);
        var session = await OpenAsync(earlier, own);
        using var shell = Shell(session);
        var editor = await OpenTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        var row = RowOf(pane, 1);

        Assert.Equal($"Before this instruction, at the start of line {LineOf(pane, _add)}, at IL #{row} with earlier hooks (#1 in the original)." + _byNumberHint, editor.Where.Note);
        await PickAsync(pane, pane.OfferForRow(FirstRowOf(pane, earlier) + 1));
        Assert.Contains($"at IL #{FirstRowOf(pane, earlier) + 1} with earlier hooks (inside the code of A).", editor.Where.Note, StringComparison.Ordinal);
    });

    [Fact]
    public Task Without_earlier_hooks_it_gives_one() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B");
        var idle = Modify("Nothing", order: 1);
        var behind = Simple("C", order: 2);
        var session = await OpenAsync(own, idle, behind);
        using var shell = Shell(session);

        Assert.Equal("Before this statement, at IL #1." + _byLineHint, (await OpenTabAsync(shell, own)).Where.Note);

        // Behind a hook that changes nothing there is one number too.
        session.Apply("remove", project => HookEdits.RemoveHook(project, own.Id));
        Assert.Equal("Before this statement, at IL #1." + _byLineHint, (await OpenTabAsync(shell, behind)).Where.Note);
    });

    // ------------------------------------------------------------------------------------------------------------------------ typing the number

    [Theory]
    [InlineData(IndexBase.Original)]
    [InlineData(IndexBase.Modified)]
    public Task A_typed_index_counts_the_shown_body(IndexBase indexBase) => UiThread.RunAsync(async () =>
    {
        var earlier = Simple("A");
        var own = Modify("B", order: 1, indexBase: indexBase);
        var session = await OpenAsync(earlier, own);
        using var shell = Shell(session);
        var editor = await OpenTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        var row = RowOf(pane, 4);
        Assert.NotEqual(4, row);

        // The box has the number of the row the hook is at.
        Assert.Equal(indexBase == IndexBase.Original ? $"{RowOf(pane, 1)}" : "1", editor.InjectionIndexText);
        Assert.Equal("#" + editor.InjectionIndexText, editor.Where.PositionText);

        editor.InjectionIndexText = $"{row}";
        Assert.True(editor.HasPendingEdits);
        Assert.Equal(PlaceOf(own), PlaceOf(session, own));
        Assert.True(editor.Commit());
        Assert.Equal((indexBase == IndexBase.Original ? 4 : row, indexBase), PlaceOf(session, own));
        Assert.Equal((PlaceOf(session, own).Index, indexBase), (editor.InjectionIndex, editor.IndexBase));
        Assert.Equal($"{row}", editor.InjectionIndexText);
        Assert.False(editor.HasPendingEdits);

        // In the game's own code both the box and what is typed count that.
        pane.Version = CodeVersion.Original;
        Assert.Equal("4", editor.InjectionIndexText);
        editor.InjectionIndexText = "3";
        Assert.True(editor.Commit());
        Assert.Equal((indexBase == IndexBase.Original ? 3 : RowOf(pane, 3), indexBase), PlaceOf(session, own));

        // A number of an instruction A inserted has no number in the game.
        pane.Version = CodeVersion.WithHooks;
        var inserted = FirstRowOf(pane, earlier);
        editor.InjectionIndexText = $"{inserted}";
        Assert.True(editor.Commit());
        Assert.Equal((inserted, IndexBase.Modified), PlaceOf(session, own));
        Assert.Equal(IndexBase.Modified, editor.IndexBase);

        // One undo step each.
        Assert.True(session.Undo());
        Assert.Equal((indexBase == IndexBase.Original ? 3 : RowOf(pane, 3), indexBase), PlaceOf(session, own));
        Assert.Equal((PlaceOf(session, own).Index, indexBase), (editor.InjectionIndex, editor.IndexBase));
    });

    [Fact]
    public Task A_typed_index_that_has_no_place_is_said_and_not_applied() => UiThread.RunAsync(async () =>
    {
        var own = Modify("B", order: 1);
        var session = await OpenAsync(Simple("A"), own);
        using var shell = Shell(session);
        var editor = await OpenTabAsync(shell, own);

        editor.InjectionIndexText = "500";

        Assert.Equal("The method has no instruction #500.", editor.InjectionIndexError);
        Assert.Contains("The method has no instruction #500.", editor.ValidationErrors);
        Assert.True(editor.HasPendingEdits);
        Assert.False(editor.Commit());
        Assert.False(session.CanUndo);
        Assert.Equal("500", editor.InjectionIndexText);

        // The number it has is no edit.
        editor.InjectionIndexText = $"{RowOf(editor.OriginalCode!, 1)}";
        Assert.Null(editor.InjectionIndexError);
        Assert.Empty(editor.ValidationErrors);
        Assert.False(editor.HasPendingEdits);

        editor.InjectionIndexText = "x";
        Assert.Equal("Enter a whole number", editor.InjectionIndexError);
    });

    // The user meant an instruction of the body they saw, and the number is another one's in the next body.
    [Fact]
    public Task A_number_typed_before_the_earlier_hooks_changed_is_not_read_as_one_of_the_new_body() => UiThread.RunAsync(async () =>
    {
        var earlier = Modify("A", instructions: Nop);
        var own = Modify("B", order: 1);
        var session = await OpenAsync(earlier, own);
        using var shell = Shell(session);
        var editor = await OpenTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        editor.InjectionIndexText = "5";
        Assert.Null(editor.InjectionIndexError);
        var gate = HoldPreview();

        session.Apply("grow", project => HookEdits.UpdateModify(project, earlier.Id, static hook => hook with { Instructions = [Nop, Nop] }));
        Assert.False(editor.Commit());
        Assert.Equal(_reading, editor.InjectionIndexError);

        gate.SetResult();
        await SettleAsync(pane);
        Assert.Equal(("5", _retype), (editor.InjectionIndexText, editor.InjectionIndexError));
        Assert.Contains(_retype, editor.ValidationErrors);
        Assert.True(editor.HasPendingEdits);
        Assert.False(editor.Commit());
        Assert.Equal(PlaceOf(own), PlaceOf(session, own));

        // Nor when the body it was typed in is back.
        Assert.True(session.Undo());
        await SettleAsync(pane);
        Assert.Equal(_retype, editor.InjectionIndexError);

        editor.InjectionIndexText = "5";
        Assert.True(editor.Commit());
        Assert.Equal((GameNumber(pane, 5), IndexBase.Original), PlaceOf(session, own));
    });

    [Fact]
    public Task A_number_typed_on_the_game_code_while_the_earlier_hooks_are_applied_has_to_be_typed_again() => UiThread.RunAsync(async () =>
    {
        var own = Modify("B", order: 1);
        var session = await OpenAsync(Simple("A"), own);
        var gate = HoldPreview();
        using var shell = Shell(session);
        shell.OpenHookCommand.Execute(own.Id);
        var editor = (HookEditorViewModel)shell.SelectedTab!.Content!;
        var pane = editor.OriginalCode!;
        await WaitForAsync(() => pane.State == CodeViewState.Ready && pane.Il.State == MethodListingState.Ready);

        editor.InjectionIndexText = "4";
        Assert.Equal(_reading, editor.InjectionIndexError);
        gate.SetResult();
        await SettleAsync(pane);

        Assert.Equal(_retype, editor.InjectionIndexError);
        Assert.False(editor.Commit());
        Assert.False(session.CanUndo);
    });

    [Fact]
    public Task A_number_typed_before_the_reading_starts_is_not_stored_behind_earlier_hooks() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B", order: 1, index: 1);
        var session = await OpenAsync(Simple("A"), own);
        using var shell = Shell(session);
        using var pane = MethodCodeViewModel.ForHook(own.Id, session, _code, _assemblies);
        using var editor = new SimpleHookEditorViewModel(own.Id, session, shell.ApplyEdit, _dialogs) { OriginalCode = pane };

        editor.InjectionIndexText = "4";

        Assert.Equal(_reading, editor.InjectionIndexError);
        Assert.False(editor.Commit());
        Assert.Equal(PlaceOf(own), PlaceOf(session, own));
    });

    [Fact]
    public Task A_typed_number_outlives_an_edit_that_leaves_the_body_as_it_is() => UiThread.RunAsync(async () =>
    {
        var earlier = Modify("A", instructions: Nop);
        var own = Modify("B", order: 1);
        var session = await OpenAsync(earlier, own);
        using var shell = Shell(session);
        var editor = await OpenTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        editor.InjectionIndexText = "5";
        var shown = pane.Preview;

        session.Apply("rename", project => HookEdits.UpdateModify(project, earlier.Id, static hook => hook with { HookName = "Renamed" }));
        await SettleAsync(pane);

        Assert.NotSame(shown, pane.Preview);
        Assert.Null(editor.InjectionIndexError);
        Assert.True(editor.Commit());
        Assert.Equal((GameNumber(pane, 5), IndexBase.Original), PlaceOf(session, own));
    });

    [Fact]
    public Task A_number_typed_before_a_game_update_is_not_stored_for_the_new_method() => UiThread.RunAsync(async () =>
    {
        var own = Modify("B");
        var session = await OpenAsync(own);
        using var shell = Shell(session);
        var editor = await OpenTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        editor.InjectionIndexText = "3";
        Assert.Null(editor.InjectionIndexError);

        CorpusGame.WriteUpdatedBuild(session.Project.TargetDirectory);
        pane.Il.ReloadCommand.Execute(null);
        Assert.False(editor.Commit());
        await WaitForAsync(() => pane.State == CodeViewState.Ready && pane.Il.State == MethodListingState.Ready && pane.Text.Contains("Health++", StringComparison.Ordinal));

        Assert.Equal(_retype, editor.InjectionIndexError);
        Assert.False(editor.Commit());
        Assert.Equal((1, IndexBase.Original), PlaceOf(session, own));
    });

    [Theory]
    [InlineData(IndexBase.Original, true)]
    [InlineData(IndexBase.Modified, true)]
    [InlineData(IndexBase.Original, false)]
    [InlineData(IndexBase.Modified, false)]
    public Task A_number_past_the_end_of_the_shown_body_is_refused(IndexBase indexBase, bool behind) => UiThread.RunAsync(async () =>
    {
        var own = Modify("B", order: 1, indexBase: indexBase);
        var session = behind ? await OpenAsync(Simple("A"), own) : await OpenAsync(own);
        using var shell = Shell(session);
        var editor = await OpenTabAsync(shell, own);
        var count = editor.OriginalCode!.Il.Rows.Length;

        editor.InjectionIndexText = $"{count}";

        Assert.Equal($"The method has no instruction #{count}.", editor.InjectionIndexError);
        Assert.False(editor.Commit());
        editor.InjectionIndexText = $"{count - 1}";
        Assert.Null(editor.InjectionIndexError);
        Assert.True(editor.Commit());
    });

    [Fact]
    public Task The_number_of_a_removed_instruction_can_be_typed_for_the_row_that_has_it_now() => UiThread.RunAsync(async () =>
    {
        var own = Modify("B", order: 1, index: 2);
        var session = await OpenAsync(Modify("A", index: 2) with { RemoveCount = 1 }, own);
        using var shell = Shell(session);
        var editor = await OpenTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        Assert.Equal("2", editor.InjectionIndexText);
        Assert.Contains("The number counts the untouched game method.", editor.Where.Note, StringComparison.Ordinal);
        Assert.False(editor.HasPendingEdits);

        editor.InjectionIndexText = "2";

        Assert.True(editor.HasPendingEdits);
        Assert.True(editor.Commit());
        Assert.Equal((3, IndexBase.Original), PlaceOf(session, own));
        Assert.Equal(3, GameNumber(pane, 2));
        Assert.DoesNotContain("The number counts", editor.Where.Note, StringComparison.Ordinal);
    });

    [Fact]
    public Task The_arrows_of_an_IL_hook_are_off_while_the_code_is_read() => UiThread.RunAsync(async () =>
    {
        var own = Modify("B", index: 3);
        var session = await OpenAsync(own);
        var answer = new TaskCompletionSource<DecompileResult>();
        var slow = new FakeGameCodeService { OnDecompileAsync = (_, _, _) => new ValueTask<DecompileResult>(answer.Task) };
        using var shell = new EditorViewModel(session, _dialogs, new FakeFilePickerService(), new FakeWindowService(), _assemblies, new FakePatchRunner(), code: slow);
        shell.OpenHookCommand.Execute(own.Id);
        var editor = (HookEditorViewModel)shell.SelectedTab!.Content!;
        var pane = editor.OriginalCode!;
        await WaitForAsync(() => pane.Il.State == MethodListingState.Ready);

        Assert.Equal(CodeViewState.Loading, pane.State);
        Assert.False(editor.Where.PreviousCommand.CanExecute(null));
        Assert.False(editor.Where.NextCommand.CanExecute(null));

        answer.SetResult(new DecompileResult(DecompileOutcome.Failed, "The decompiler failed.", null));
        await WaitForAsync(() => pane.State == CodeViewState.Failed);
        Assert.True(editor.Where.PreviousCommand.CanExecute(null));
        Assert.True(editor.Where.NextCommand.CanExecute(null));
    });

    [Theory]
    [InlineData(IndexBase.Original, "The number counts the untouched game method.")]
    [InlineData(IndexBase.Modified, "The number counts the method with the earlier hooks applied, which the code shown does not include yet.")]
    public Task Without_a_preview_a_typed_index_is_stored_as_it_is_and_the_note_says_what_it_counts(IndexBase indexBase, string counts) => UiThread.RunAsync(async () =>
    {
        var own = Modify("B", order: 1, index: 3, indexBase: indexBase);
        var session = await OpenAsync(Simple("A"), own);
        _previews.OnPreview = static (_, _, _, _, _) => ValueTask.FromResult(new PreviewedMethod(null, null, "The method could not be woven."));
        using var shell = Shell(session);
        var editor = await OpenTabAsync(shell, own);

        Assert.Equal("3", editor.InjectionIndexText);
        Assert.Contains(counts, editor.Where.Note, StringComparison.Ordinal);
        editor.InjectionIndexText = "5";
        Assert.True(editor.Commit());

        Assert.Equal((5, indexBase), PlaceOf(session, own));
        Assert.Contains(counts, editor.Where.Note, StringComparison.Ordinal);
    });

    [Theory]
    [InlineData(IndexBase.Original)]
    [InlineData(IndexBase.Modified)]
    public Task Looking_at_both_versions_and_leaving_changes_nothing(IndexBase indexBase) => UiThread.RunAsync(async () =>
    {
        var simple = Simple("B", order: 1, index: 2, indexBase: indexBase);
        var modify = Modify("C", order: 2, index: 2, indexBase: indexBase);
        var session = await OpenAsync(Simple("A"), simple, modify);
        var before = session.Project;
        using var shell = Shell(session);

        foreach (var hook in new HookDefinition[] { simple, modify })
        {
            var editor = await OpenTabAsync(shell, hook);
            var pane = editor.OriginalCode!;
            foreach (var version in new[] { CodeVersion.Original, CodeVersion.WithHooks, CodeVersion.Original })
            {
                pane.Version = version;
                pane.SelectLineCommand.Execute(LineOf(pane, _return));
                pane.SelectIlRowCommand.Execute(pane.Il.Rows[^1]);
                Assert.False(editor.HasPendingEdits);
            }

            Assert.False(editor.Commit());
            Assert.Equal(PlaceOf(hook), (editor.InjectionIndex, editor.IndexBase));

            // Another field is saved without the place.
            editor.Description = "Looked at";
            Assert.True(editor.Commit());
            Assert.Equal(PlaceOf(hook), PlaceOf(session, hook));
            Assert.True(session.Undo());
            await shell.CloseTabCommand.ExecuteAsync(shell.SelectedTab);
        }

        Assert.Equal(before, session.Project);
        Assert.False(session.CanUndo);
    });

    [Fact]
    public Task MoveTo_is_one_edit_and_says_whether_it_was_made() => UiThread.RunAsync(async () =>
    {
        var own = Simple("B");
        var session = await OpenAsync(own);
        using var shell = Shell(session);
        var editor = await OpenTabAsync(shell, own);
        var told = new List<string>();
        session.Changed += (_, change) => told.Add(change.Description);

        Assert.True(editor.MoveTo(new NewHookPlace(2, IndexBase.Modified)));
        Assert.False(editor.MoveTo(new NewHookPlace(2, IndexBase.Modified)));

        Assert.Equal(["Move B"], told);
        Assert.Equal((2, IndexBase.Modified), PlaceOf(session, own));
        Assert.Equal((2, IndexBase.Modified), (editor.InjectionIndex, editor.IndexBase));
        shell.Dispose();
        Assert.False(editor.MoveTo(new NewHookPlace(1, IndexBase.Modified)));
    });
}
