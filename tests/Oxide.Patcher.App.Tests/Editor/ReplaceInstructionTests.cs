using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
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
/// "Replace this instruction": the IL hook moves to the instruction, removes it and inserts a copy of it for the user to edit.
/// </summary>
public sealed class ReplaceInstructionTests : IDisposable
{
    private const string _help = "Removes this instruction and puts a copy of it in the hook, to edit";
    private const string _last = "The last instruction of a method cannot be removed.";
    private const string _changed = "The code changed; choose the instruction again.";

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    private readonly TempDirectory _temp = new();
    private readonly GameCodeService _code = new();
    private readonly GameAssemblyService _assemblies = new();
    private readonly MethodPreviewService _real;
    private readonly FakeMethodPreviewService _previews = new();
    private readonly List<IDisposable> _disposables = [];

    public ReplaceInstructionTests()
    {
        _real = new MethodPreviewService(_code);
        _previews.OnPreview = _real.PreviewAsync;
        _previews.OnWeave = _real.WeaveAsync;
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

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    private static string Replacing(string opCode) => $"Replacing {opCode}. Edit the copy under Instructions inserted.";

    private static ModifyHook Modify(string name, int order = 0, int index = 1, int removed = 0, IndexBase indexBase = IndexBase.Original, params InstructionData[] instructions) =>
        new(HookId.From(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, name), name, name, null, null, CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, "hash", false, null, null, order, null)
        {
            InjectionIndex = index,
            IndexBase = indexBase,
            RemoveCount = removed,
            Instructions = [.. instructions],
        };

    private static InstructionData Nop { get; } = new("nop", OpType.None, null, false);

    private async Task<ProjectSession> OpenAsync(params HookDefinition[] hooks)
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        var project = new Project("Replacing", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [.. hooks], [], [])])]);

        return await EditorCorpus.OpenAsync(_temp, project, "project", Token);
    }

    private EditorViewModel Shell(ProjectSession session, FakeFilePickerService? picker = null)
    {
        var shell = new EditorViewModel(session, new FakeDialogService(), picker ?? new FakeFilePickerService(), new FakeWindowService(), _assemblies, new FakePatchRunner(), code: _code, previews: _previews);
        _disposables.Add(shell);

        return shell;
    }

    private static async Task<HookEditorViewModel> OpenTabAsync(EditorViewModel shell, HookDefinition hook)
    {
        shell.OpenHookCommand.Execute(hook.Id);
        var editor = Assert.IsAssignableFrom<HookEditorViewModel>(shell.SelectedTab!.Content);
        await SettleAsync(editor.OriginalCode!);

        return editor;
    }

    private static async Task<ModifyHookEditorViewModel> OpenIlTabAsync(EditorViewModel shell, ModifyHook hook) =>
        Assert.IsType<ModifyHookEditorViewModel>(await OpenTabAsync(shell, hook));

    private static async Task SettleAsync(MethodCodeViewModel pane)
    {
        await NavigationRig.WaitForReadyAsync(pane);
        await pane.PreviewWork.WaitAsync(_timeout, Token);
        await pane.WeaveWork.WaitAsync(_timeout, Token);
    }

    // As a click on the row in the IL does.
    private static PickOffer Select(MethodCodeViewModel pane, int row)
    {
        pane.SelectIlRowCommand.Execute(pane.Il.Rows[row]);

        return Assert.IsType<PickOffer>(pane.ReplaceOffer);
    }

    private static async Task ReplaceAsync(ModifyHookEditorViewModel editor, int row)
    {
        var pane = editor.OriginalCode!;
        var offer = Select(pane, row);
        Assert.True(offer.IsAvailable, offer.Reason);
        Assert.True(editor.ReplaceCommand.CanExecute(offer));
        await editor.ReplaceCommand.ExecuteAsync(offer).WaitAsync(_timeout, Token);
        await SettleAsync(pane);
    }

    private static async Task ConfirmAsync(ModifyHookEditorViewModel editor)
    {
        await editor.ConfirmReplaceCommand.ExecuteAsync(null).WaitAsync(_timeout, Token);
        await SettleAsync(editor.OriginalCode!);
    }

    private static int RowOf(MethodCodeViewModel pane, string opCode, string operand = "") =>
        pane.Il.Rows.First(row => row.Index >= 0 && row.OpCode == opCode && row.Operand.EndsWith(operand, StringComparison.Ordinal)).Index;

    private static ModifyHook HookOf(ProjectSession session, HookDefinition hook) => (ModifyHook)HookEdits.Find(session.Project, hook.Id)!.Value.Hook;

    private static void AssertHolds(ProjectSession session, HookDefinition hook, int index, IndexBase indexBase, params InstructionData[] instructions)
    {
        var stored = HookOf(session, hook);
        Assert.Equal((index, indexBase, 1), (stored.InjectionIndex, stored.IndexBase, stored.RemoveCount));
        Assert.Equal(instructions, stored.Instructions);
    }

    private static InstructionData Field(string opCode) => new(opCode, OpType.Field, "Game|Game.Player|Health", false);

    // ------------------------------------------------------------------------------------------------------------------------ tests

    [Fact]
    public Task Replacing_moves_the_hook_removes_one_and_inserts_the_copy_in_one_undoable_edit() => UiThread.RunAsync(async () =>
    {
        var hook = Modify("A");
        var session = await OpenAsync(hook);
        using var shell = Shell(session);
        var editor = await OpenIlTabAsync(shell, hook);
        var pane = editor.OriginalCode!;
        var store = RowOf(pane, "stfld");
        var offer = Select(pane, store);
        Assert.Equal((true, _help, (string?)null, (int?)store), (offer.IsAvailable, offer.Help, offer.Reason, offer.Row));
        Assert.Same(editor, pane.Replacer);

        await ReplaceAsync(editor, store);

        Assert.Null(editor.ReplaceQuestion);
        Assert.Null(shell.Error);
        AssertHolds(session, hook, store, IndexBase.Original, Field("stfld"));
        Assert.Equal(1, editor.RemoveCount);
        Assert.Equal("stfld", Assert.Single(editor.Instructions).OpCode);
        Assert.Equal(Replacing("stfld"), editor.Message);
        Assert.False(editor.HasPendingEdits);
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
        Assert.Equal((1, 0, 0), (HookOf(session, hook).InjectionIndex, HookOf(session, hook).RemoveCount, HookOf(session, hook).Instructions.Length));
        Assert.Null(editor.Message);
    });

    [Fact]
    public Task An_untouched_copy_is_replaced_without_asking() => UiThread.RunAsync(async () =>
    {
        var hook = Modify("A");
        var session = await OpenAsync(hook);
        using var shell = Shell(session);
        var editor = await OpenIlTabAsync(shell, hook);
        var pane = editor.OriginalCode!;
        await ReplaceAsync(editor, RowOf(pane, "stfld"));

        // The row the hook replaces with that copy already offers nothing more.
        var again = Select(pane, RowOf(pane, "stfld"));
        Assert.Equal((false, "The hook replaces this instruction with a copy of it already."), (again.IsAvailable, again.Reason));
        Assert.False(editor.ReplaceCommand.CanExecute(again));

        var add = RowOf(pane, "add");
        await ReplaceAsync(editor, add);

        Assert.Null(editor.ReplaceQuestion);
        AssertHolds(session, hook, add, IndexBase.Original, new InstructionData("add", OpType.None, null, false));
    });

    [Fact]
    public Task Instructions_the_user_made_are_asked_about() => UiThread.RunAsync(async () =>
    {
        var hook = Modify("A", instructions: [Nop, Nop, Nop]);
        var session = await OpenAsync(hook);
        using var shell = Shell(session);
        var editor = await OpenIlTabAsync(shell, hook);
        var pane = editor.OriginalCode!;
        var store = RowOf(pane, "stfld");

        await ReplaceAsync(editor, store);

        Assert.Equal($"Replace the 3 instructions in this hook with a copy of #{store}? The hook then removes that instruction and inserts the copy.", editor.ReplaceQuestion);
        Assert.Equal(3, HookOf(session, hook).Instructions.Length);
        Assert.False(session.CanUndo);

        editor.KeepInstructionsCommand.Execute(null);

        Assert.Null(editor.ReplaceQuestion);
        Assert.Equal(3, HookOf(session, hook).Instructions.Length);

        await ReplaceAsync(editor, store);
        await ConfirmAsync(editor);

        Assert.Null(editor.ReplaceQuestion);
        AssertHolds(session, hook, store, IndexBase.Original, Field("stfld"));
        Assert.Equal(Replacing("stfld"), editor.Message);
    });

    // The view gives the question the focus when it appears, so a second one must appear and not only change its text.
    [Fact]
    public Task Asking_about_another_row_opens_the_question_anew() => UiThread.RunAsync(async () =>
    {
        var hook = Modify("A", instructions: [Nop]);
        var session = await OpenAsync(hook);
        using var shell = Shell(session);
        var editor = await OpenIlTabAsync(shell, hook);
        var pane = editor.OriginalCode!;
        await ReplaceAsync(editor, RowOf(pane, "stfld"));
        var add = RowOf(pane, "add");
        var asked = new List<string?>();
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(editor.ReplaceQuestion))
            {
                asked.Add(editor.ReplaceQuestion);
            }
        };

        await ReplaceAsync(editor, add);

        Assert.Equal([null, $"Replace the instruction in this hook with a copy of #{add}? The hook then removes that instruction and inserts the copy."], asked);
    });

    [Fact]
    public Task A_copy_the_user_has_typed_in_is_asked_about() => UiThread.RunAsync(async () =>
    {
        var hook = Modify("A");
        var session = await OpenAsync(hook);
        using var shell = Shell(session);
        var editor = await OpenIlTabAsync(shell, hook);
        var pane = editor.OriginalCode!;
        await ReplaceAsync(editor, RowOf(pane, "stfld"));
        var add = RowOf(pane, "add");

        // Typed and not yet taken: it would be lost as much as a taken edit.
        editor.Instructions[0].OpCode = "pop";
        Assert.Null(editor.Message);
        await ReplaceAsync(editor, add);

        Assert.Equal($"Replace the instruction in this hook with a copy of #{add}? The hook then removes that instruction and inserts the copy.", editor.ReplaceQuestion);
        Assert.Equal("stfld", Assert.Single(HookOf(session, hook).Instructions).OpCode);
    });

    [Fact]
    public Task An_earlier_hooks_instruction_can_be_replaced_too() => UiThread.RunAsync(async () =>
    {
        var call = new InstructionData("call", OpType.Method, "Game|Game.Player|Update", false);
        var earlier = Modify("A", instructions: [new InstructionData("ldarg_0", OpType.None, null, false), call]);
        var own = Modify("B", order: 1);
        var session = await OpenAsync(earlier, own);
        using var shell = Shell(session);
        var editor = await OpenIlTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        var row = RowOf(pane, "call", "|Update");

        await ReplaceAsync(editor, row);

        AssertHolds(session, own, row, IndexBase.Modified, call);
        Assert.Equal(Replacing("call"), editor.Message);
    });

    // A branch of the copy counts the method with the earlier hooks, whichever code the row was picked in.
    [Fact]
    public Task A_row_picked_in_the_game_code_is_copied_from_the_method_with_the_earlier_hooks() => UiThread.RunAsync(async () =>
    {
        var earlier = Modify("A", instructions: [Nop, Nop]);
        var own = Modify("B", order: 1);
        var session = await OpenAsync(earlier, own);
        using var shell = Shell(session);
        var editor = await OpenIlTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        pane.Version = CodeVersion.Original;
        var jump = RowOf(pane, "br_s");
        var target = int.Parse(pane.Il.Rows[jump].Operand, System.Globalization.CultureInfo.InvariantCulture);

        await ReplaceAsync(editor, jump);

        AssertHolds(session, own, jump, IndexBase.Original, new InstructionData("br_s", OpType.Instruction, (long)(target + 2), false));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_question_about_code_that_has_changed_replaces_nothing(bool confirms) => UiThread.RunAsync(async () =>
    {
        var earlier = Modify("A", instructions: [Nop]);
        var own = Modify("B", order: 1, index: 1, instructions: [Nop]);
        var session = await OpenAsync(earlier, own);
        using var shell = Shell(session);
        var editor = await OpenIlTabAsync(shell, own);
        var pane = editor.OriginalCode!;
        await ReplaceAsync(editor, RowOf(pane, "stfld"));
        Assert.NotNull(editor.ReplaceQuestion);
        var stored = HookOf(session, own);

        // The earlier hook changes: the rows are numbered anew.
        Assert.True(shell.ApplyEdit("Change A", project => HookEdits.UpdateModify(project, earlier.Id, hook => hook with { Instructions = [Nop, Nop] })));
        await SettleAsync(pane);
        if (confirms)
        {
            await ConfirmAsync(editor);
        }

        Assert.Null(editor.ReplaceQuestion);
        Assert.Equal(_changed, editor.Message);
        Assert.Equal(stored, HookOf(session, own));
    });

    [Fact]
    public Task An_offer_made_of_other_code_does_nothing() => UiThread.RunAsync(async () =>
    {
        var hook = Modify("A");
        var session = await OpenAsync(hook);
        using var shell = Shell(session);
        var editor = await OpenIlTabAsync(shell, hook);
        var pane = editor.OriginalCode!;
        var offer = Select(pane, RowOf(pane, "stfld"));
        pane.HaveGameFilesChangedAsync = () => Task.FromResult(true);

        await editor.ReplaceCommand.ExecuteAsync(offer);

        Assert.False(session.CanUndo);
        Assert.Equal(_changed, editor.Message);
    });

    [Fact]
    public Task Game_files_that_change_while_the_question_is_open_are_said_to_have() => UiThread.RunAsync(async () =>
    {
        var hook = Modify("A", instructions: [Nop]);
        var session = await OpenAsync(hook);
        using var shell = Shell(session);
        var editor = await OpenIlTabAsync(shell, hook);
        var pane = editor.OriginalCode!;
        await ReplaceAsync(editor, RowOf(pane, "stfld"));
        pane.HaveGameFilesChangedAsync = () => Task.FromResult(true);

        await ConfirmAsync(editor);

        Assert.Null(editor.ReplaceQuestion);
        Assert.Equal(_changed, editor.Message);
        Assert.False(session.CanUndo);
    });

    // What is typed into a row, or into a box the replacement writes anew, goes with what is replaced: it does not stand in its way.
    [Theory]
    [InlineData("an instruction")]
    [InlineData("the remove count")]
    [InlineData("the index")]
    public Task Invalid_values_that_are_replaced_do_not_stop_the_replacement(string typedInto) => UiThread.RunAsync(async () =>
    {
        var hook = Modify("A", instructions: [Nop]);
        var session = await OpenAsync(hook);
        using var shell = Shell(session);
        var editor = await OpenIlTabAsync(shell, hook);
        var pane = editor.OriginalCode!;
        var store = RowOf(pane, "stfld");
        switch (typedInto)
        {
            case "an instruction":
                editor.Instructions[0].OpCode = "bogus";
                break;
            case "the remove count":
                editor.RemoveCountText = "-1";
                break;
            default:
                editor.InjectionIndexText = "-1";
                break;
        }

        Assert.True(editor.HasErrors);

        await ReplaceAsync(editor, store);
        await ConfirmAsync(editor);

        Assert.Equal(Replacing("stfld"), editor.Message);
        Assert.False(editor.HasErrors);
        AssertHolds(session, hook, store, IndexBase.Original, Field("stfld"));
    });

    [Fact]
    public Task A_replacement_an_empty_hook_name_stops_says_so() => UiThread.RunAsync(async () =>
    {
        var hook = Modify("A");
        var session = await OpenAsync(hook);
        using var shell = Shell(session);
        var editor = await OpenIlTabAsync(shell, hook);
        editor.HookName = " ";

        await ReplaceAsync(editor, RowOf(editor.OriginalCode!, "stfld"));

        Assert.Equal("The instruction was not replaced: the hook name must not be empty.", editor.Message);
        Assert.False(session.CanUndo);
    });

    [Fact]
    public Task A_replacement_the_project_does_not_take_says_so() => UiThread.RunAsync(async () =>
    {
        var hook = Modify("A", instructions: [Nop]);
        var session = await OpenAsync(hook);
        var picker = new FakeFilePickerService();
        using var shell = Shell(session, picker);
        var editor = await OpenIlTabAsync(shell, hook);
        await ReplaceAsync(editor, RowOf(editor.OriginalCode!, "stfld"));
        var gate = new TaskCompletionSource();
        picker.SaveGate = gate.Task;
        picker.Answer(_temp.Combine("busy", "busy.opproj"));
        var saving = shell.SaveAsCommand.ExecuteAsync(null);
        Assert.True(shell.IsBusy);

        await ConfirmAsync(editor);

        Assert.Equal("The instruction was not replaced: the project could not be changed.", editor.Message);
        Assert.Equal("A save is in progress.", shell.Error);
        Assert.False(session.CanUndo);
        gate.SetResult();
        await saving.WaitAsync(_timeout, Token);
    });

    [Fact]
    public Task A_row_that_cannot_be_copied_disables_the_button_with_the_reason() => UiThread.RunAsync(async () =>
    {
        var hook = Modify("A");
        var session = await OpenAsync(hook);
        using var shell = Shell(session);
        var editor = await OpenIlTabAsync(shell, hook);
        var pane = editor.OriginalCode!;

        var offer = Select(pane, pane.Il.Rows.Length - 1);

        Assert.Equal((false, _last, (int?)null), (offer.IsAvailable, offer.Reason, offer.Row));
        Assert.Equal(_last, offer.Help);
        Assert.False(editor.ReplaceCommand.CanExecute(offer));
        await editor.ReplaceCommand.ExecuteAsync(offer);
        Assert.False(session.CanUndo);
    });

    [Fact]
    public Task A_Simple_hook_offers_no_Replace() => UiThread.RunAsync(async () =>
    {
        var hook = CorpusGame.Simple("A", CorpusGame.Heal, 1);
        var session = await OpenAsync(hook);
        using var shell = Shell(session);
        var editor = await OpenTabAsync(shell, hook);
        var pane = editor.OriginalCode!;

        pane.SelectIlRowCommand.Execute(pane.Il.Rows[RowOf(pane, "stfld")]);

        Assert.NotNull(pane.RowOffer);
        Assert.Null(pane.Replacer);
        Assert.Null(pane.ReplaceOffer);

        // Nor does the tab of the method, which has no hook.
        shell.OpenMethodCommand.Execute(new MethodKey(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal));
        var method = Assert.IsType<MethodCodeViewModel>(shell.SelectedTab!.Content);
        await SettleAsync(method);
        method.SelectIlRowCommand.Execute(method.Il.Rows[^1]);
        Assert.Null(method.ReplaceOffer);
    });
}
