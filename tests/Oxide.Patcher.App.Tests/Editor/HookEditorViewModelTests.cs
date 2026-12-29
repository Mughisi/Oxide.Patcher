using System.Collections.Immutable;
using System.ComponentModel;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.App.Editor;

public sealed class HookEditorViewModelTests : IDisposable
{
    private const string _branchWarning = "Branch operands refer to instruction indexes and were not renumbered";

    private static readonly InstructionData _load = HookEdits.NewInstruction("ldarg_0", OpType.None, null);
    private static readonly InstructionData _five = HookEdits.NewInstruction("ldc_i4", OpType.Int32, "5");
    private static readonly InstructionData _branch = HookEdits.NewInstruction("br", OpType.Instruction, "2");

    // Compiled without optimisation, so it has the nops of such a build: 0 nop, 1 to 3 the assignment, 4 to 7 the first call (#7), 8 nop, 9 to 11 the second, 12 nop, 13 ret.
    private const string _ilSource = """
        namespace Game
        {
            public class Connection
            {
            }

            public class Player
            {
                public Connection connection;

                public void PlayerInit(Connection c)
                {
                    connection = c;
                    SendInitialState(c, true);
                    SetFlag(256);
                }

                public void SendInitialState(Connection c, bool first)
                {
                }

                public void SetFlag(int flag)
                {
                }
            }
        }
        """;

    private const int _ilCount = 14;

    private static readonly MethodSignature _playerInit = new(MethodExposure.Public, "System.Void", "PlayerInit", ["Game.Connection"]);

    private readonly TempDirectory _temp = new();
    private readonly GameCodeService _code = new();
    private readonly GameAssemblyService _game = new();
    private readonly List<IDisposable> _disposables = [];
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeFilePickerService _picker = new();
    private readonly FakeWindowService _windows = new();
    private readonly FakeGameAssemblyService _assemblies = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        _code.Dispose();
        _game.Dispose();
        _temp.Dispose();
    }

    private async Task<(ProjectSession Session, EditorViewModel Shell)> CreateAsync(Project? project = null)
    {
        var session = await EditorCorpus.OpenAsync(_temp, project, "project", Token);

        return (session, new EditorViewModel(session, _dialogs, _picker, _windows, _assemblies, new FakePatchRunner()));
    }

    private static HookId IdOf(EditorViewModel shell, string name) => shell.HookList.Items.Single(item => item.Name == name).Id;

    private static T Open<T>(EditorViewModel shell, string name)
        where T : HookEditorViewModel
    {
        shell.OpenHookCommand.Execute(IdOf(shell, name));

        return Assert.IsType<T>(shell.SelectedTab!.Content);
    }

    private static T Hook<T>(ProjectSession session, HookId id)
        where T : HookDefinition =>
        Assert.IsType<T>(session.Project.Layers.Reverse().SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).First(hook => hook.Id == id));

    private static int UndoAll(ProjectSession session)
    {
        var steps = 0;
        while (session.Undo())
        {
            steps++;
        }

        return steps;
    }

    private static Project WithInstructions(params InstructionData[] instructions) =>
        HookEdits.UpdateModify(EditorCorpus.Project(), EditorCorpus.PlayerInit.Id, hook => hook with { Instructions = [.. instructions] });

    private static Project WithReadOnlyBaseLayer()
    {
        var project = EditorCorpus.Project();

        return project with { Layers = project.Layers.SetItem(0, project.Layers[0] with { ReadOnly = true }) };
    }

    private static ImmutableArray<InstructionData> Instructions(ProjectSession session) => Hook<ModifyHook>(session, EditorCorpus.PlayerInit.Id).Instructions;

    // ------------------------------------------------------------------------------------------------------------------------ simple hooks

    [Fact]
    public Task Editing_the_argument_string_applies_one_undoable_edit() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var before = session.Project;

        editor.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
        editor.ArgumentString = "this, p0 => ret";
        Assert.Empty(editor.ValidationErrors);
        Assert.Same(before, session.Project);

        Assert.True(editor.Commit());

        var hook = Hook<SimpleHook>(session, editor.Id);
        Assert.Equal("this, p0 => ret", hook.ArgumentString);
        Assert.Equal(ArgumentBehavior.UseArgumentString, hook.ArgumentBehavior);
        Assert.True(session.IsDirty);
        Assert.Equal(1, UndoAll(session));
        Assert.Same(before, session.Project);
        Assert.Equal(ArgumentBehavior.All, editor.ArgumentBehavior);
        Assert.Null(Hook<SimpleHook>(session, editor.Id).ArgumentString);
    });

    [Fact]
    public Task A_save_that_writes_a_context_keeps_what_is_typed() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        session.Contexts.Record(session.Project, [(editor.Id, "c1")]);
        editor.ArgumentString = "banana";

        await session.SaveAsync(Token);

        Assert.Equal("c1", Hook<SimpleHook>(session, editor.Id).ContextFingerprint);
        Assert.Equal("banana", editor.ArgumentString);
    });

    [Fact]
    public Task An_invalid_argument_string_shows_an_error_and_applies_nothing() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var before = session.Project;
        var parserMessage = ArgumentStringParser.Parse("banana").Errors[0].Message;

        editor.ArgumentString = "banana";
        editor.InjectionIndex = 7;

        var error = Assert.Single(editor.ValidationErrors);
        Assert.Contains(parserMessage, error, StringComparison.Ordinal);
        Assert.True(editor.HasErrors);
        Assert.False(editor.Commit());
        Assert.Same(before, session.Project);
        Assert.False(session.CanUndo);
        Assert.Equal("banana", editor.ArgumentString);
        Assert.Equal(7, editor.InjectionIndex);

        editor.ArgumentString = "this";
        Assert.Empty(editor.ValidationErrors);
        Assert.False(editor.HasErrors);
        Assert.True(editor.Commit());
        var hook = Hook<SimpleHook>(session, editor.Id);
        Assert.Equal("this", hook.ArgumentString);
        Assert.Equal(7, hook.InjectionIndex);
        Assert.Equal(1, UndoAll(session));
    });

    [Fact]
    public Task Changing_the_return_behavior_applies() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");

        editor.ReturnBehavior = ReturnBehavior.ExitWhenNonNull;
        Assert.True(editor.Commit());

        Assert.Equal(ReturnBehavior.ExitWhenNonNull, Hook<SimpleHook>(session, editor.Id).ReturnBehavior);
        Assert.Equal(1, UndoAll(session));
        Assert.Equal(ReturnBehavior.ExitWhenValidType, editor.ReturnBehavior);
    });

    [Fact]
    public Task Changing_the_injection_index_applies() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");

        editor.InjectionIndex = 12;
        Assert.True(editor.Commit());

        // What the number counts stays as the hook has it.
        var hook = Hook<SimpleHook>(session, editor.Id);
        Assert.Equal(12, hook.InjectionIndex);
        Assert.Equal(IndexBase.Modified, hook.IndexBase);
        Assert.Equal(1, UndoAll(session));

        var before = session.Project;
        editor.InjectionIndex = -1;
        Assert.True(editor.HasErrors);
        Assert.False(editor.Commit());
        Assert.Same(before, session.Project);
    });

    [Fact]
    public Task Text_that_is_no_number_is_kept_as_an_error_of_its_box_and_is_no_pending_edit() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");
        var errors = (System.ComponentModel.INotifyDataErrorInfo)editor;
        var number = editor.RemoveCount;

        editor.RemoveCountText = "abc";
        Assert.Equal("abc", editor.RemoveCountText);
        Assert.Equal(number, editor.RemoveCount);
        Assert.Single(errors.GetErrors(nameof(editor.RemoveCountText)));
        Assert.Empty(errors.GetErrors(nameof(editor.InjectionIndexText)));
        Assert.False(editor.HasPendingEdits);

        // The other fields can still be applied (a save does), and the text stays.
        editor.InjectionIndexText = "7";
        Assert.True(editor.Commit());
        Assert.Equal(7, Hook<ModifyHook>(session, editor.Id).InjectionIndex);
        Assert.Equal("abc", editor.RemoveCountText);

        // A number takes its place, and so does a number that comes from the project.
        editor.RemoveCountText = "3";
        Assert.Equal(3, editor.RemoveCount);
        Assert.False(errors.HasErrors);
        Assert.True(editor.Commit());
        editor.RemoveCountText = string.Empty;
        Assert.True(errors.HasErrors);
        Assert.True(session.Undo());
        Assert.Equal(number.ToString(System.Globalization.CultureInfo.InvariantCulture), editor.RemoveCountText);
        Assert.False(errors.HasErrors);
    });

    [Fact]
    public Task Shared_fields_are_edited_in_one_step_and_name_is_read_only() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var id = editor.Id;

        Assert.Equal("OnPlayerHurt", editor.Name);
        Assert.Null(typeof(HookEditorViewModel).GetProperty(nameof(HookEditorViewModel.Name))!.SetMethod);

        editor.HookName = "OnPlayerHurtRenamed";
        editor.Description = "Called when hurt";
        editor.Category = "Player";
        editor.Disabled = true;
        Assert.True(editor.Commit());

        var hook = Hook<SimpleHook>(session, id);
        Assert.Equal(id, hook.Id);
        Assert.Equal("OnPlayerHurt", hook.Name);
        Assert.Equal("OnPlayerHurtRenamed", hook.HookName);
        Assert.Equal("Called when hurt", hook.Description);
        Assert.Equal("Player", hook.Category);
        Assert.True(hook.Disabled);
        Assert.Equal("OnPlayerHurtRenamed", shell.Tabs[0].Title);
        Assert.Same(editor, shell.Tabs[0].Content);
        Assert.Equal(1, UndoAll(session));

        editor.HookName = "  ";
        Assert.True(editor.HasErrors);
        Assert.False(editor.Commit());
    });

    [Fact]
    public Task Disabling_a_hook_keeps_its_row_and_tab_and_it_can_be_enabled_again_even_after_closing_the_tab() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var order = shell.HookList.Items.Select(static item => item.Id).ToArray();

        editor.Disabled = true;
        Assert.True(editor.Commit());

        // The hook stays listed, marked disabled, in its place, and counted.
        var row = shell.HookList.Items.Single(static item => item.Name == "OnPlayerHurt");
        Assert.True(row.Disabled);
        Assert.Equal(order, shell.HookList.Items.Select(static item => item.Id));
        Assert.Equal(5, shell.HookCount);
        Assert.Same(editor, Assert.Single(shell.Tabs).Content);
        Assert.False(editor.IsDetached);

        // Close the tab and open the disabled hook again, through the list command and by selecting its row.
        shell.CloseTabCommand.Execute(shell.Tabs[0]);
        Assert.Empty(shell.Tabs);
        shell.OpenHookCommand.Execute(row.Id);
        var reopened = Assert.IsType<SimpleHookEditorViewModel>(shell.SelectedTab!.Content);
        Assert.True(reopened.Disabled);

        reopened.Disabled = false;
        Assert.True(reopened.Commit());
        Assert.False(Hook<SimpleHook>(session, reopened.Id).Disabled);
        Assert.False(row.Disabled);

        // One undo step per toggle; the editor and the row follow undo and redo.
        Assert.Equal(2, UndoAll(session));
        Assert.False(reopened.Disabled);
        Assert.False(row.Disabled);
        session.Redo();
        Assert.True(reopened.Disabled);
        Assert.True(row.Disabled);
        session.Redo();
        Assert.False(reopened.Disabled);
        Assert.Equal(order, shell.HookList.Items.Select(static item => item.Id));
    });


    [Fact]
    public Task Commit_with_nothing_pending_applies_nothing() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var calls = 0;
        session.Changed += (_, _) => calls++;

        Assert.False(editor.Commit());
        editor.Description = string.Empty;
        editor.InjectionIndex = 5;
        editor.InjectionIndex = 1;
        Assert.False(editor.Commit());

        Assert.Equal(0, calls);
        Assert.False(session.CanUndo);
        Assert.Empty(editor.ValidationErrors);
    });

    // ------------------------------------------------------------------------------------------------------------------------ modify hooks

    [Fact]
    public Task Modify_rows_can_be_added_removed_moved_and_duplicated() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync(WithInstructions(_load, _five));
        var editor = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");
        var nop = HookEdits.NewInstruction("nop", OpType.None, null);
        Assert.Equal(2, editor.Instructions.Count);

        // Add below the first row.
        editor.AddBelowCommand.Execute(editor.Instructions[0]);
        Assert.Equal([_load, nop, _five], Instructions(session));
        Assert.Equal(["ldarg_0", "nop", "ldc_i4"], editor.Instructions.Select(static row => row.OpCode));
        Assert.Equal([0, 1, 2], editor.Instructions.Select(static row => row.Index));

        // Duplicate the last row.
        editor.DuplicateCommand.Execute(editor.Instructions[2]);
        Assert.Equal([_load, nop, _five, _five], Instructions(session));

        // Move the second row down, then the last one up.
        editor.MoveDownCommand.Execute(editor.Instructions[1]);
        Assert.Equal([_load, _five, nop, _five], Instructions(session));
        editor.MoveUpCommand.Execute(editor.Instructions[3]);
        Assert.Equal([_load, _five, _five, nop], Instructions(session));

        // Remove the second row.
        editor.RemoveCommand.Execute(editor.Instructions[1]);
        Assert.Equal([_load, _five, nop], Instructions(session));

        // Ends are clamped: nothing changes and nothing is recorded.
        var steady = session.Project;
        editor.MoveUpCommand.Execute(editor.Instructions[0]);
        editor.MoveDownCommand.Execute(editor.Instructions[^1]);
        Assert.Same(steady, session.Project);

        // Without a row, a new row goes to the end.
        editor.AddBelowCommand.Execute(null);
        Assert.Equal([_load, _five, nop, nop], Instructions(session));

        // Every structural command was one undo step.
        Assert.Equal(6, UndoAll(session));
        Assert.Equal(["ldarg_0", "ldc_i4"], editor.Instructions.Select(static row => row.OpCode));
    });

    [Fact]
    public Task Adding_a_row_to_an_empty_list_and_removing_the_last_row_work() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync(WithInstructions());
        var editor = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");
        Assert.Empty(editor.Instructions);

        editor.AddBelowCommand.Execute(null);
        Assert.Single(editor.Instructions);
        editor.RemoveCommand.Execute(editor.Instructions[0]);

        Assert.Empty(editor.Instructions);
        Assert.Empty(Instructions(session));
        Assert.Equal(2, UndoAll(session));
    });

    [Fact]
    public Task Editing_an_operand_applies_one_edit_and_keeps_other_rows() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync(WithInstructions(_load, _five, _branch));
        var editor = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");
        var before = session.Project;

        editor.Instructions[1].Operand = "7";
        editor.Instructions[2].Operand = "4";
        editor.Instructions[2].ReferencesNewInstruction = true;
        Assert.Same(before, session.Project);
        Assert.True(editor.Commit());

        Assert.Equal(
            [_load, HookEdits.NewInstruction("ldc_i4", OpType.Int32, "7"), HookEdits.NewInstruction("br", OpType.Instruction, "4") with { ReferencesNewInstruction = true }],
            Instructions(session));
        Assert.Equal(4L, Instructions(session)[2].Operand);
        Assert.False(editor.Commit());
        Assert.Equal(_load, Instructions(session)[0]);
        Assert.Equal(1, UndoAll(session));
        Assert.Equal("5", editor.Instructions[1].Operand);
        Assert.False(editor.Instructions[2].ReferencesNewInstruction);
    });

    [Fact]
    public Task Changing_the_opcode_and_optype_of_a_row_applies() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync(WithInstructions(_load, _five));
        var editor = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");

        editor.Instructions[0].OpCode = "ldarg_1";
        editor.Instructions[1].OpType = OpType.Int64;
        editor.RemoveCount = 3;
        editor.InjectionIndex = 4;
        Assert.True(editor.Commit());

        var hook = Hook<ModifyHook>(session, editor.Id);
        Assert.Equal("ldarg_1", hook.Instructions[0].OpCode);
        Assert.Equal(OpType.Int64, hook.Instructions[1].OpType);
        Assert.Equal(3, hook.RemoveCount);
        Assert.Equal(4, hook.InjectionIndex);
        Assert.Equal(1, UndoAll(session));
    });

    [Fact]
    public Task Opcode_must_be_known() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync(WithInstructions(_load, _five));
        var editor = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");
        var before = session.Project;

        editor.Instructions[1].OpCode = "not_an_opcode";

        Assert.True(editor.HasErrors);
        Assert.Contains(editor.ValidationErrors, static error => error.Contains("not_an_opcode", StringComparison.Ordinal));
        Assert.NotNull(editor.Instructions[1].Error);
        Assert.False(editor.Commit());

        // A structural command does not apply the invalid row either.
        editor.AddBelowCommand.Execute(editor.Instructions[0]);
        Assert.Same(before, session.Project);
        Assert.Equal(2, editor.Instructions.Count);
        Assert.Equal("not_an_opcode", editor.Instructions[1].OpCode);

        editor.Instructions[1].OpCode = "ldarg_1";
        Assert.Empty(editor.ValidationErrors);
        Assert.Null(editor.Instructions[1].Error);
        Assert.True(editor.Commit());
        Assert.Equal("ldarg_1", Instructions(session)[1].OpCode);
    });

    [Fact]
    public Task A_structural_edit_warns_when_a_row_branches_to_an_instruction_index() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync(WithInstructions(_load, _branch));
        var editor = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");
        Assert.Null(editor.BranchWarning);

        editor.AddBelowCommand.Execute(editor.Instructions[0]);

        Assert.Equal(_branchWarning, editor.BranchWarning);
        Assert.Equal(2L, Instructions(session)[2].Operand);

        // Removing the only branch clears the warning.
        editor.RemoveCommand.Execute(editor.Instructions[2]);
        Assert.Null(editor.BranchWarning);

        // An undo reloads the editor from the project and clears it as well.
        editor.AddBelowCommand.Execute(null);
        session.Undo();
        Assert.Null(editor.BranchWarning);
    });

    [Fact]
    public Task A_structural_edit_without_branches_has_no_warning() => UiThread.RunAsync(async () =>
    {
        var (_, shell) = await CreateAsync(WithInstructions(_load, _five));
        var editor = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");

        editor.DuplicateCommand.Execute(editor.Instructions[0]);

        Assert.Null(editor.BranchWarning);
    });

    // ------------------------------------------------------------------------------------------------------------------------ the IL hook's place and branches

    private static ModifyHook IlHook(string name, int index, params InstructionData[] instructions) =>
        new(HookId.From(CorpusGame.AssemblyFile, CorpusGame.TypeName, _playerInit, name), name, name, null, null, CorpusGame.AssemblyFile, CorpusGame.TypeName, _playerInit, "hash=", false, null, null, 0, null)
        {
            InjectionIndex = index,
            IndexBase = IndexBase.Original,
            Instructions = [.. instructions],
        };

    // The editor of the last hook given, over the compiled method, with the code and the IL read.
    private async Task<(ProjectSession Session, ModifyHookEditorViewModel Editor)> OpenIlAsync(params ModifyHook[] hooks)
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, CorpusGame.AssemblyFile), CorpusCompiler.Compile(_ilSource, "Game", FakeOxideCore.Build()), Token);
        var project = new Project("Code", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [.. hooks], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "il", Token);
        if (session.Project.TargetDirectory != folder)
        {
            session.Apply("game folder", p => p with { TargetDirectory = folder });
        }

        var shell = new EditorViewModel(session, _dialogs, _picker, _windows, _assemblies, new FakePatchRunner());
        _disposables.Add(shell);
        var id = hooks[^1].Id;
        var editor = new ModifyHookEditorViewModel(id, session, shell.ApplyEdit, _dialogs)
        {
            OriginalCode = MethodCodeViewModel.ForHook(id, session, _code, _game),
        };
        _disposables.Add(editor);
        await editor.OriginalCode!.LoadCommand.ExecuteAsync(null);
        Assert.Equal(_ilCount, editor.OriginalIl!.Rows.Length);

        return (session, editor);
    }

    private static ModifyHook IlHookOf(ProjectSession session, ModifyHookEditorViewModel editor) => Hook<ModifyHook>(session, editor.Id);

    [Fact]
    public Task Where_names_the_instruction_of_an_IL_hook() => UiThread.RunAsync(async () =>
    {
        var (session, editor) = await OpenIlAsync(IlHook("OnInit", 7));

        Assert.Equal("#7", editor.Where.PositionText);
        Assert.Equal("call SendInitialState(Connection, bool)", editor.Where.TargetText);
        Assert.Equal("call Game|Game.Player|SendInitialState", editor.Where.TargetToolTip);
        Assert.Equal("Before this instruction, in the middle of line 4. Use the arrows, click the number to type it, or Move hook here on a code line or IL row.", editor.Where.Note);
        Assert.Equal("Previous instruction", editor.Where.PreviousName);
        Assert.Equal("Next instruction", editor.Where.NextName);

        editor.InjectionIndex = 4;
        Assert.True(editor.Commit());

        Assert.Equal(4, IlHookOf(session, editor).InjectionIndex);
        Assert.Equal("#4", editor.Where.PositionText);
        Assert.Equal("ldarg_0", editor.Where.TargetText);
        Assert.Equal("Before this instruction, at the start of line 4. Use the arrows, click the number to type it, or Move hook here on a code line or IL row.", editor.Where.Note);
    });

    [Fact]
    public Task With_instructions_removed_it_says_replaces() => UiThread.RunAsync(async () =>
    {
        var (_, editor) = await OpenIlAsync(IlHook("OnInit", 7));

        editor.RemoveCount = 1;
        Assert.True(editor.Commit());
        Assert.Equal("Replaces this instruction, in the middle of line 4. Use the arrows, click the number to type it, or Move hook here on a code line or IL row.", editor.Where.Note);

        editor.InjectionIndex = 4;
        editor.RemoveCount = 3;
        Assert.True(editor.Commit());
        Assert.Equal("Replaces 3 instructions from this one, at the start of line 4. Use the arrows, click the number to type it, or Move hook here on a code line or IL row.", editor.Where.Note);
    });

    [Fact]
    public Task The_arrows_move_one_instruction() => UiThread.RunAsync(async () =>
    {
        var (session, editor) = await OpenIlAsync(IlHook("OnInit", 0, _five));
        var before = session.Project;
        Assert.False(editor.Where.PreviousCommand.CanExecute(null));

        // A row that is typed and not applied stays typed.
        editor.Instructions[0].Operand = "typed";
        Assert.True(editor.HasPendingEdits);

        for (var index = 1; index < _ilCount; index++)
        {
            editor.Where.NextCommand.Execute(null);
            Assert.Equal(index, IlHookOf(session, editor).InjectionIndex);
            Assert.Equal($"#{index}", editor.Where.PositionText);
        }

        Assert.False(editor.Where.NextCommand.CanExecute(null));
        editor.Where.PreviousCommand.Execute(null);
        Assert.Equal(_ilCount - 2, IlHookOf(session, editor).InjectionIndex);
        Assert.Equal("typed", editor.Instructions[0].Operand);
        Assert.Equal(_five, IlHookOf(session, editor).Instructions[0]);
        Assert.Equal(_ilCount, UndoAll(session));
        Assert.Same(before, session.Project);
        Assert.Equal("#0", editor.Where.PositionText);
    });

    [Fact]
    public Task The_removed_count_steps_from_0_to_the_end_of_the_method() => UiThread.RunAsync(async () =>
    {
        var (session, editor) = await OpenIlAsync(IlHook("OnInit", _ilCount - 3, _five));
        Assert.False(editor.DecreaseRemovedCommand.CanExecute(null));
        Assert.True(editor.IncreaseRemovedCommand.CanExecute(null));
        editor.Instructions[0].Operand = "typed";

        editor.IncreaseRemovedCommand.Execute(null);
        Assert.Equal(1, IlHookOf(session, editor).RemoveCount);
        Assert.Equal("1", editor.RemoveCountText);
        Assert.StartsWith("Replaces this instruction", editor.Where.Note, StringComparison.Ordinal);
        editor.IncreaseRemovedCommand.Execute(null);
        Assert.Equal(2, IlHookOf(session, editor).RemoveCount);

        // The last instruction of a method cannot be removed.
        Assert.False(editor.IncreaseRemovedCommand.CanExecute(null));
        editor.IncreaseRemovedCommand.Execute(null);
        Assert.Equal(2, IlHookOf(session, editor).RemoveCount);
        Assert.Equal("typed", editor.Instructions[0].Operand);
        Assert.Equal(_five, IlHookOf(session, editor).Instructions[0]);

        editor.DecreaseRemovedCommand.Execute(null);
        editor.DecreaseRemovedCommand.Execute(null);
        Assert.Equal(0, IlHookOf(session, editor).RemoveCount);
        Assert.False(editor.DecreaseRemovedCommand.CanExecute(null));

        // Each step is one undo step.
        Assert.Equal(4, UndoAll(session));

        // The number can also be typed.
        editor.RemoveCountText = "2";
        Assert.True(editor.DecreaseRemovedCommand.CanExecute(null));
        Assert.False(editor.IncreaseRemovedCommand.CanExecute(null));
    });

    [Fact]
    public Task Without_code_the_removed_count_has_no_end() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");

        for (var step = 0; step < 3; step++)
        {
            Assert.True(editor.IncreaseRemovedCommand.CanExecute(null));
            editor.IncreaseRemovedCommand.Execute(null);
        }

        Assert.Equal(3, Hook<ModifyHook>(session, editor.Id).RemoveCount);
        Assert.Equal("The method's code is not there.", editor.Where.TargetText);
        Assert.False(editor.Where.NextCommand.CanExecute(null));
    });

    [Fact]
    public Task A_branch_operand_says_where_it_lands() => UiThread.RunAsync(async () =>
    {
        var (_, editor) = await OpenIlAsync(IlHook(
            "OnInit",
            0,
            HookEdits.NewInstruction("br_s", OpType.Instruction, "4"),
            HookEdits.NewInstruction("br_s", OpType.Instruction, "2") with { ReferencesNewInstruction = true },
            _load,
            HookEdits.NewInstruction("br", OpType.Instruction, "900")));
        var rows = editor.Instructions;
        var told = new List<string?>();
        rows[0].PropertyChanged += (_, e) => told.Add(e.PropertyName);

        Assert.Equal("→ #4 in the IL: ldarg_0", rows[0].OperandHint);
        Assert.Equal("→ instruction 2 of this hook", rows[1].OperandHint);
        Assert.Null(rows[2].OperandHint);
        Assert.Equal("→ #900: the method has no such instruction", rows[3].OperandHint);

        rows[0].Operand = "7";
        Assert.Contains(nameof(InstructionRowViewModel.OperandHint), told);
        Assert.Equal("→ #7 in the IL: call SendInitialState(Connection, bool)", rows[0].OperandHint);

        rows[1].Operand = "9";
        Assert.Equal("→ instruction 9: this hook has no such instruction", rows[1].OperandHint);
        rows[0].ReferencesNewInstruction = true;
        Assert.Equal("→ instruction 7: this hook has no such instruction", rows[0].OperandHint);
        rows[0].Operand = "soon";
        Assert.Null(rows[0].OperandHint);
    });

    [Theory]
    [InlineData(IndexBase.Modified)]
    [InlineData(IndexBase.Original)]
    public Task Behind_a_hook_that_changes_the_method_a_branch_operand_says_only_its_number(IndexBase indexBase) => UiThread.RunAsync(async () =>
    {
        // A branch counts the method as the earlier hooks left it, whatever the injection index counts.
        var (session, editor) = await OpenIlAsync(
            IlHook("OnFirst", 0, _load),
            IlHook("OnSecond", 7, HookEdits.NewInstruction("br", OpType.Instruction, "4")) with { IndexBase = indexBase, Order = 1 });

        Assert.Equal("→ #4", editor.Instructions[0].OperandHint);
        if (indexBase == IndexBase.Modified)
        {
            // No instruction of the game's own body is shown for the number, which the arrows move all the same.
            Assert.Equal("#7", editor.Where.PositionText);
            Assert.Equal("The index counts instructions that earlier hooks added, so it has no place in the original code.", editor.Where.TargetText);
            Assert.Equal("The number counts the method with the earlier hooks applied, which the code shown does not include yet. Use the arrows, or click the number to type it.", editor.Where.Note);
            Assert.True(editor.Where.NextCommand.CanExecute(null));
        }

        // Without the earlier hook the operand counts the method as it is shown.
        session.Apply("disable", p => HookEdits.UpdateModify(p, IlHook("OnFirst", 0).Id, static hook => hook with { Disabled = true }));
        Assert.Equal("→ #4 in the IL: ldarg_0", editor.Instructions[0].OperandHint);
    });

    // ------------------------------------------------------------------------------------------------------------------------ reload, detach, dispose

    [Fact]
    public Task Undo_reloads_the_editor_from_the_project() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var changes = new List<string?>();
        editor.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        editor.InjectionIndex = 9;
        editor.HookName = "Edited";
        Assert.True(editor.Commit());
        editor.Description = "pending text that is never committed";
        Assert.Equal("Edited", editor.HookName);

        shell.UndoCommand.Execute(null);

        Assert.Equal(1, editor.InjectionIndex);
        Assert.Equal("OnPlayerHurt", editor.HookName);
        Assert.Equal(string.Empty, editor.Description ?? string.Empty);
        Assert.Contains(nameof(SimpleHookEditorViewModel.InjectionIndex), changes);

        session.Redo();
        Assert.Equal(9, editor.InjectionIndex);
        Assert.Equal("Edited", editor.HookName);
    });

    [Fact]
    public Task Saving_does_not_discard_pending_text() => UiThread.RunAsync(async () =>
    {
        var (_, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        editor.ArgumentString = "banana";

        await shell.SaveCommand.ExecuteAsync(null);

        Assert.Equal("banana", editor.ArgumentString);
        Assert.True(editor.HasErrors);
    });

    [Fact]
    public Task An_edit_of_another_hook_does_not_disturb_pending_text() => UiThread.RunAsync(async () =>
    {
        var (_, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        editor.ArgumentString = "this";

        Assert.True(shell.ApplyEdit("other", EditorCorpus.SetIndex(IdOf(shell, "OnEntitySpawned"), 8)));

        Assert.Equal("this", editor.ArgumentString);
    });

    [Fact]
    public Task The_editor_detaches_when_its_hook_is_gone_and_stops_reacting() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var id = IdOf(shell, "OnPlayerHurt");
        using var editor = new SimpleHookEditorViewModel(id, session, shell.ApplyEdit, _dialogs);
        Assert.False(editor.IsDetached);

        Assert.True(shell.ApplyEdit("remove", EditorCorpus.Remove(id)));

        Assert.True(editor.IsDetached);
        Assert.False(editor.Commit());
        Assert.False(editor.ConvertCommand.CanExecute(null));

        session.Undo();
        Assert.True(editor.IsDetached);
    });

    [Fact]
    public Task Dispose_stops_the_editor_following_the_session() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var id = IdOf(shell, "OnPlayerHurt");
        var editor = new SimpleHookEditorViewModel(id, session, shell.ApplyEdit, _dialogs);

        editor.Dispose();
        editor.Dispose();
        Assert.True(shell.ApplyEdit("rename", EditorCorpus.Rename(id, "Elsewhere")));

        Assert.Equal("OnPlayerHurt", editor.HookName);
        Assert.False(editor.IsDetached);
    });

    [Fact]
    public Task The_constructor_rejects_bad_arguments() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var id = IdOf(shell, "OnPlayerHurt");

        Assert.Throws<ArgumentNullException>(() => new SimpleHookEditorViewModel(id, null!, shell.ApplyEdit, _dialogs));
        Assert.Throws<ArgumentNullException>(() => new SimpleHookEditorViewModel(id, session, null!, _dialogs));
        Assert.Throws<ArgumentNullException>(() => new SimpleHookEditorViewModel(id, session, shell.ApplyEdit, null!));
        Assert.Throws<ArgumentException>(() => new SimpleHookEditorViewModel(new HookId("0000000000000000"), session, shell.ApplyEdit, _dialogs));
        Assert.Throws<ArgumentException>(() => new ModifyHookEditorViewModel(id, session, shell.ApplyEdit, _dialogs));
    });

    // ------------------------------------------------------------------------------------------------------------------------ read-only

    [Fact]
    public Task Read_only_layer_hooks_open_read_only() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync(WithReadOnlyBaseLayer());
        var simple = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var modify = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");
        var before = session.Project;

        Assert.True(simple.IsReadOnly);
        simple.HookName = "Nope";
        simple.InjectionIndex = 40;
        simple.ArgumentString = "banana";
        Assert.Equal("OnPlayerHurt", simple.HookName);
        Assert.Equal(1, simple.InjectionIndex);
        Assert.Empty(simple.ValidationErrors);
        Assert.False(simple.Commit());
        Assert.False(simple.ConvertCommand.CanExecute(null));

        Assert.True(modify.IsReadOnly);
        modify.Instructions[0].OpCode = "ldarg_1";
        Assert.Equal("nop", modify.Instructions[0].OpCode);
        Assert.False(modify.AddBelowCommand.CanExecute(modify.Instructions[0]));
        Assert.False(modify.RemoveCommand.CanExecute(modify.Instructions[0]));
        Assert.False(modify.MoveUpCommand.CanExecute(modify.Instructions[0]));
        Assert.False(modify.MoveDownCommand.CanExecute(modify.Instructions[0]));
        Assert.False(modify.DuplicateCommand.CanExecute(modify.Instructions[0]));
        modify.AddBelowCommand.Execute(modify.Instructions[0]);
        Assert.Single(modify.Instructions);
        Assert.False(modify.Commit());

        Assert.Same(before, session.Project);
        Assert.Null(shell.Error);

        // A hook of an editable layer next to them is editable.
        var killed = Open<SimpleHookEditorViewModel>(shell, "OnPlayerKilled");
        Assert.False(killed.IsReadOnly);
    });

    [Fact]
    public Task The_injection_index_of_an_Initialize_Oxide_hook_is_edited_and_undone() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<InitOxideHookViewModel>(shell, "InitOxide");
        var before = session.Project;
        Assert.False(editor.IsReadOnly);
        Assert.Equal((3, "3"), (editor.InjectionIndex, editor.InjectionIndexText));

        editor.InjectionIndexText = "7";
        Assert.True(editor.HasPendingEdits);
        Assert.Same(before, session.Project);
        Assert.True(editor.Commit());

        var hook = Hook<InitOxideHook>(session, editor.Id);
        Assert.Equal((7, IndexBase.Modified), (hook.InjectionIndex, hook.IndexBase));
        Assert.False(editor.HasPendingEdits);
        Assert.Equal(1, UndoAll(session));
        Assert.Same(before, session.Project);
        Assert.Equal((3, "3"), (editor.InjectionIndex, editor.InjectionIndexText));
    });

    [Fact]
    public Task A_negative_or_non_number_index_is_not_applied() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<InitOxideHookViewModel>(shell, "InitOxide");
        var before = session.Project;

        editor.InjectionIndexText = "-1";
        Assert.Equal(["The injection index must not be negative."], editor.ValidationErrors);
        Assert.False(editor.Commit());

        // Text that is no number stays in the box as an error of it; the number stays the last good one.
        editor.InjectionIndexText = "3";
        editor.InjectionIndexText = "abc";
        Assert.Equal(("abc", 3), (editor.InjectionIndexText, editor.InjectionIndex));
        Assert.True(((INotifyDataErrorInfo)editor).HasErrors);
        Assert.False(editor.Commit());
        Assert.Same(before, session.Project);
    });

    [Fact]
    public Task Its_common_fields_can_be_edited() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<InitOxideHookViewModel>(shell, "InitOxide");

        editor.HookName = "OnBoot";
        editor.Description = "Loads Oxide.";
        editor.Category = "Server";
        editor.Disabled = true;
        Assert.True(editor.Commit());

        var hook = Hook<InitOxideHook>(session, editor.Id);
        Assert.Equal(("OnBoot", "Loads Oxide.", "Server", true, 3), (hook.HookName, hook.Description, hook.Category, hook.Disabled, hook.InjectionIndex));
        Assert.Equal(1, UndoAll(session));
    });

    [Fact]
    public Task It_still_cannot_be_converted() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<InitOxideHookViewModel>(shell, "InitOxide");
        var before = session.Project;

        Assert.False(editor.HasKindChoice);
        Assert.False(editor.ConvertCommand.CanExecute(null));
        Assert.False(editor.SelectKindCommand.CanExecute(HookKind.Simple));

        // A conversion that is run all the same applies nothing, not even what is typed.
        editor.Description = "typed";
        await editor.ConvertCommand.ExecuteAsync(null);
        await editor.SelectKindCommand.ExecuteAsync(HookKind.Modify);

        Assert.Same(before, session.Project);
        Assert.Empty(_dialogs.Confirmations);
        Assert.Empty(_dialogs.ConvertPrompts);
    });

    [Fact]
    public Task It_is_flagged_and_deleted_like_any_hook() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<InitOxideHookViewModel>(shell, "InitOxide");

        editor.ToggleFlagCommand.Execute(null);
        Assert.True(Hook<InitOxideHook>(session, editor.Id).Flagged);
        editor.AskToDeleteCommand.Execute(null);
        editor.DeleteCommand.Execute(null);

        Assert.Null(HookEdits.Find(session.Project, editor.Id));
        Assert.True(editor.IsDetached);
    });

    // ------------------------------------------------------------------------------------------------------------------------ convert

    [Fact]
    public Task Convert_modify_to_simple_asks_for_the_new_settings_and_keeps_identity() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");
        var id = editor.Id;
        _dialogs.ConvertScript = dialog =>
        {
            dialog.ReturnBehavior = ReturnBehavior.ExitWhenValidType;
            dialog.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
            dialog.ArgumentString = "this, p0";
        };

        await editor.ConvertCommand.ExecuteAsync(null);

        Assert.Single(_dialogs.ConvertPrompts);
        var hook = Hook<SimpleHook>(session, id);
        Assert.Equal(id, hook.Id);
        Assert.Equal("OnPlayerInit", hook.Name);
        Assert.Equal(2, hook.InjectionIndex);
        Assert.Equal(ReturnBehavior.ExitWhenValidType, hook.ReturnBehavior);
        Assert.Equal(ArgumentBehavior.UseArgumentString, hook.ArgumentBehavior);
        Assert.Equal("this, p0", hook.ArgumentString);

        // The tab now shows an editor of the new kind; the old one stopped following the project.
        var simple = Assert.IsType<SimpleHookEditorViewModel>(shell.SelectedTab!.Content);
        Assert.Equal(id, shell.SelectedTab.HookId);
        Assert.Equal("this, p0", simple.ArgumentString);
        Assert.True(editor.IsDetached);
        Assert.Single(shell.Tabs);

        // One undo step brings the Modify hook and its editor back.
        Assert.Equal(1, UndoAll(session));
        var back = Assert.IsType<ModifyHookEditorViewModel>(shell.SelectedTab.Content);
        Assert.Single(back.Instructions);
        Assert.Equal(id, back.Id);
        Assert.Single(shell.Tabs);
    });

    [Fact]
    public Task Convert_cancelled_changes_nothing() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");
        var before = session.Project;
        _dialogs.ConvertAnswer = false;
        _dialogs.ConvertScript = static dialog => dialog.ArgumentBehavior = ArgumentBehavior.JustThis;

        await editor.ConvertCommand.ExecuteAsync(null);

        Assert.Single(_dialogs.ConvertPrompts);
        Assert.Same(before, session.Project);
        Assert.False(session.CanUndo);
        Assert.Same(editor, shell.SelectedTab!.Content);
        Assert.False(editor.IsDetached);

        // A dialog that is accepted with an argument string the parser rejects does not convert either.
        _dialogs.ConvertAnswer = true;
        _dialogs.ConvertScript = static dialog => dialog.ArgumentString = "banana";
        await editor.ConvertCommand.ExecuteAsync(null);
        Assert.Same(before, session.Project);
    });

    [Fact]
    public Task Convert_simple_to_modify_confirms_first_and_starts_with_no_instructions() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var id = editor.Id;
        var before = session.Project;

        _dialogs.ConfirmAnswer = false;
        await editor.ConvertCommand.ExecuteAsync(null);
        Assert.Same(before, session.Project);
        Assert.Same(editor, shell.SelectedTab!.Content);

        _dialogs.ConfirmAnswer = true;
        await editor.ConvertCommand.ExecuteAsync(null);

        var confirmation = _dialogs.Confirmations[^1];
        Assert.Equal("This hook's argument settings are removed. You can undo this.", confirmation.Message);
        Assert.Equal("Convert", confirmation.Accept);
        var hook = Hook<ModifyHook>(session, id);
        Assert.Equal(id, hook.Id);
        Assert.Empty(hook.Instructions);
        Assert.Equal(1, hook.InjectionIndex);
        var modify = Assert.IsType<ModifyHookEditorViewModel>(shell.SelectedTab.Content);
        Assert.Empty(modify.Instructions);
        Assert.Equal(1, UndoAll(session));
        Assert.IsType<SimpleHookEditorViewModel>(shell.SelectedTab.Content);
    });

    [Fact]
    public Task Convert_commits_pending_fields_first_and_refuses_when_they_are_invalid() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var before = session.Project;
        editor.ArgumentString = "banana";

        await editor.ConvertCommand.ExecuteAsync(null);

        Assert.Same(before, session.Project);
        Assert.Empty(_dialogs.Confirmations);
        Assert.True(editor.HasErrors);

        editor.ArgumentString = null;
        editor.InjectionIndex = 6;
        await editor.ConvertCommand.ExecuteAsync(null);

        Assert.Equal(6, Hook<ModifyHook>(session, editor.Id).InjectionIndex);
        Assert.Equal(2, UndoAll(session));
    });

    [Fact]
    public Task Convert_ignores_a_second_start_while_it_waits_for_the_dialog() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");
        var gate = new TaskCompletionSource<bool>();
        var asked = 0;
        var gated = new GatedDialogs(_dialogs, gate.Task, () => asked++);
        using var gatedEditor = new ModifyHookEditorViewModel(editor.Id, session, shell.ApplyEdit, gated);

        var first = gatedEditor.ConvertCommand.ExecuteAsync(null);
        Assert.False(gatedEditor.ConvertCommand.CanExecute(null));
        var second = gatedEditor.ConvertCommand.ExecuteAsync(null);
        await second;
        Assert.Equal(1, asked);

        gate.SetResult(false);
        await first;
        Assert.True(gatedEditor.ConvertCommand.CanExecute(null));
        Assert.False(session.CanUndo);
    });

    // ------------------------------------------------------------------------------------------------------------------------ shell wiring

    [Fact]
    public Task Opening_a_hook_creates_the_matching_editor_as_the_tab_content() => UiThread.RunAsync(async () =>
    {
        var (_, shell) = await CreateAsync();

        Assert.Equal(HookKind.Simple, Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt").Kind);
        Assert.Equal(HookKind.Modify, Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit").Kind);
        Assert.Equal(HookKind.InitializeOxide, Open<InitOxideHookViewModel>(shell, "InitOxide").Kind);
        Assert.Equal(3, shell.Tabs.Count);

        // Opening again focuses the tab and keeps its editor.
        var content = shell.Tabs[0].Content;
        shell.OpenHookCommand.Execute(IdOf(shell, "OnPlayerHurt"));
        Assert.Same(content, shell.SelectedTab!.Content);
        Assert.Equal(3, shell.Tabs.Count);
    });

    [Fact]
    public Task Closing_a_tab_disposes_its_editor_and_disposing_the_shell_disposes_the_rest() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var hurt = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var init = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");
        var spawned = Open<SimpleHookEditorViewModel>(shell, "OnEntitySpawned");

        shell.CloseTabCommand.Execute(shell.Tabs[0]);

        // Disposed editors no longer follow the project: an outside rename does not reach them.
        session.Apply("rename", EditorCorpus.Rename(hurt.Id, "Elsewhere"));
        Assert.Equal("OnPlayerHurt", hurt.HookName);
        Assert.Equal(init.Id, shell.Tabs[0].HookId);

        session.Apply("rename", EditorCorpus.Rename(spawned.Id, "Elsewhere2"));
        Assert.Equal("Elsewhere2", spawned.HookName);

        shell.Dispose();
        session.Apply("rename again", EditorCorpus.Rename(spawned.Id, "Elsewhere3"));
        Assert.Equal("Elsewhere2", spawned.HookName);
    });

    [Fact]
    public Task Undo_and_redo_commands_do_nothing_while_the_shell_is_busy() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        Assert.True(shell.ApplyEdit("edit", EditorCorpus.SetIndex(IdOf(shell, "OnPlayerHurt"), 9)));
        var gate = new TaskCompletionSource();
        _picker.SaveGate = gate.Task;
        _picker.Answer(_temp.Combine("copy", "copy.opproj"));
        var saving = shell.SaveAsCommand.ExecuteAsync(null);
        Assert.True(shell.IsBusy);

        shell.UndoCommand.Execute(null);
        Assert.True(session.CanUndo);
        Assert.Equal(9, Hook<SimpleHook>(session, IdOf(shell, "OnPlayerHurt")).InjectionIndex);

        gate.SetResult();
        await saving;
        shell.UndoCommand.Execute(null);
        Assert.False(session.CanUndo);

        _picker.SaveGate = null;
    });

    [Fact]
    public Task HasPendingEdits_follows_the_fields_that_differ_from_the_hook_and_tells_the_view() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var changes = new List<string?>();
        editor.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.False(editor.HasPendingEdits);

        // A typed value that differs from the hook is pending, whether it is valid or not; typing the hook's own value back is not.
        editor.Description = "typed";
        Assert.True(editor.HasPendingEdits);
        Assert.Contains(nameof(HookEditorViewModel.HasPendingEdits), changes);
        editor.Description = null;
        Assert.False(editor.HasPendingEdits);
        editor.ArgumentString = "banana";
        Assert.True(editor.HasErrors);
        Assert.True(editor.HasPendingEdits);

        // A commit applies it; an undo reloads from the project and drops what was pending.
        editor.ArgumentString = null;
        editor.Category = "Players";
        Assert.True(editor.HasPendingEdits);
        Assert.True(editor.Commit());
        Assert.False(editor.HasPendingEdits);
        editor.Disabled = true;
        Assert.True(editor.HasPendingEdits);
        Assert.True(session.Undo());
        Assert.False(editor.HasPendingEdits);
    });

    [Fact]
    public Task HasPendingEdits_counts_the_rows_of_a_modify_editor_and_the_index_of_the_Initialize_Oxide_hook() => UiThread.RunAsync(async () =>
    {
        var (_, shell) = await CreateAsync(WithInstructions(_load, _five));
        var modify = Open<ModifyHookEditorViewModel>(shell, "OnPlayerInit");
        Assert.False(modify.HasPendingEdits);
        modify.Instructions[1].Operand = "6";
        Assert.True(modify.HasPendingEdits);
        modify.Instructions[1].Operand = "5";
        Assert.False(modify.HasPendingEdits);

        var init = Open<InitOxideHookViewModel>(shell, "InitOxide");
        init.InjectionIndex = 4;
        Assert.True(init.HasPendingEdits);
        init.InjectionIndex = 3;
        Assert.False(init.HasPendingEdits);
    });

    // ------------------------------------------------------------------------------------------------------------------------ delete and flag

    // PlayerKilled (the custom layer) is on the method of PlayerHurt and is applied after it.
    private static Project WithPlayerKilledBuiltOnPlayerHurt() =>
        HookEdits.UpdateSimple(EditorCorpus.Project(), EditorCorpus.PlayerKilled.Id, hook => hook with { BaseHookName = "OnPlayerHurt" });

    [Fact]
    public Task Delete_asks_first_and_Keep_changes_nothing() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync(WithPlayerKilledBuiltOnPlayerHurt());
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var before = session.Project;

        // Nothing is deleted without the question.
        editor.DeleteCommand.Execute(null);
        Assert.Same(before, session.Project);
        Assert.False(editor.IsAskingToDelete);

        editor.AskToDeleteCommand.Execute(null);
        Assert.True(editor.IsAskingToDelete);
        Assert.Equal(
            "The hook after it stays, and OnPlayerKilled becomes the first. Its injection index counts the instructions this hook adds: check where it lands.",
            editor.DeleteNote);

        editor.KeepCommand.Execute(null);
        Assert.False(editor.IsAskingToDelete);
        editor.DeleteCommand.Execute(null);
        Assert.Same(before, session.Project);
        Assert.False(session.CanUndo);
    });

    [Fact]
    public Task The_delete_note_follows_the_project_while_the_question_is_open() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync(WithPlayerKilledBuiltOnPlayerHurt());
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        editor.AskToDeleteCommand.Execute(null);

        Assert.True(shell.ApplyEdit("Disable", project => HookEdits.UpdateSimple(project, EditorCorpus.PlayerKilled.Id, hook => hook with { Disabled = true })));

        Assert.True(editor.IsAskingToDelete);
        Assert.Equal("The hook after it stays, and OnPlayerKilled becomes the first.", editor.DeleteNote);
    });

    [Fact]
    public Task Delete_removes_the_hook_in_one_undoable_edit_and_closes_its_tab() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var before = session.Project;

        editor.AskToDeleteCommand.Execute(null);
        editor.DeleteCommand.Execute(null);

        Assert.Empty(shell.Tabs);
        Assert.DoesNotContain(shell.HookList.Items, static item => item.Name == "OnPlayerHurt");
        Assert.True(editor.IsDetached);
        Assert.False(editor.IsAskingToDelete);
        Assert.False(editor.DeleteCommand.CanExecute(null));
        Assert.False(editor.ToggleFlagCommand.CanExecute(null));
        Assert.Equal(1, UndoAll(session));
        Assert.Same(before, session.Project);
    });

    [Fact]
    public Task Delete_while_a_field_holds_invalid_text_deletes_all_the_same() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        editor.ArgumentString = "banana";

        editor.AskToDeleteCommand.Execute(null);
        editor.DeleteCommand.Execute(null);

        Assert.Empty(shell.Tabs);
        Assert.Null(HookEdits.Find(session.Project, EditorCorpus.PlayerHurt.Id));
        Assert.Equal(1, UndoAll(session));
    });

    [Fact]
    public Task Delete_applies_what_is_typed_first_so_that_undo_brings_it_back() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        editor.Description = "typed and not yet applied";

        editor.AskToDeleteCommand.Execute(null);
        editor.DeleteCommand.Execute(null);

        Assert.True(session.Undo());
        Assert.Equal("typed and not yet applied", Hook<SimpleHook>(session, EditorCorpus.PlayerHurt.Id).Description);
        Assert.Equal(1, UndoAll(session));
    });

    [Fact]
    public Task Undo_brings_the_hook_back_with_its_links() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync(WithPlayerKilledBuiltOnPlayerHurt());
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var before = session.Project;

        editor.AskToDeleteCommand.Execute(null);
        editor.DeleteCommand.Execute(null);
        Assert.Null(Hook<SimpleHook>(session, EditorCorpus.PlayerKilled.Id).BaseHookName);

        Assert.True(session.Undo());
        Assert.Same(before, session.Project);
        Assert.Equal("OnPlayerHurt", Hook<SimpleHook>(session, EditorCorpus.PlayerKilled.Id).BaseHookName);
    });

    [Fact]
    public Task Deleting_an_override_shows_the_version_that_applies_again() => UiThread.RunAsync(async () =>
    {
        var project = EditorCorpus.Project();
        var custom = project.Layers[1];
        var changed = EditorCorpus.PlayerHurt with { InjectionIndex = 9 };
        project = project with { Layers = project.Layers.SetItem(1, custom with { Manifests = [custom.Manifests[0] with { Hooks = custom.Manifests[0].Hooks.Add(changed) }] }) };
        var (_, shell) = await CreateAsync(project);
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        Assert.Equal("custom", editor.LayerName);

        editor.AskToDeleteCommand.Execute(null);
        Assert.StartsWith("Only the version in custom.opj is removed. The one in base.opj applies again.", editor.DeleteNote, StringComparison.Ordinal);
        editor.DeleteCommand.Execute(null);

        var under = Assert.IsType<SimpleHookEditorViewModel>(Assert.Single(shell.Tabs).Content);
        Assert.NotSame(editor, under);
        Assert.True(editor.IsDetached);
        Assert.Equal("base", under.LayerName);
        Assert.Equal(1, under.InjectionIndex);
    });

    [Fact]
    public Task The_editor_names_the_layer_file_and_the_one_it_overrides() => UiThread.RunAsync(async () =>
    {
        var project = EditorCorpus.Project();
        var custom = project.Layers[1];
        var changed = EditorCorpus.PlayerHurt with { InjectionIndex = 9 };
        project = project with { Layers = project.Layers.SetItem(1, custom with { Manifests = [custom.Manifests[0] with { Hooks = custom.Manifests[0].Hooks.Add(changed) }] }) };
        var (session, shell) = await CreateAsync(project);
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var killed = Open<SimpleHookEditorViewModel>(shell, "OnPlayerKilled");

        Assert.Equal(("custom.opj", true, "Overrides base.opj"), (editor.LayerFileName, editor.IsOverride, editor.OverrideText));
        Assert.Equal(("custom.opj", false, (string?)null), (killed.LayerFileName, killed.IsOverride, killed.OverrideText));

        // The version underneath goes: the one on top overrides nothing any more.
        var raised = new List<string?>();
        editor.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        session.Apply("remove the lower version", static p => p with { Layers = p.Layers.SetItem(0, p.Layers[0] with { Manifests = [p.Layers[0].Manifests[1]] }) });

        Assert.False(editor.IsDetached);
        Assert.False(editor.IsOverride);
        Assert.Null(editor.OverrideText);
        Assert.Contains(nameof(HookEditorViewModel.IsOverride), raised);
        Assert.Contains(nameof(HookEditorViewModel.OverrideText), raised);
    });

    [Fact]
    public Task An_editor_is_replaced_when_its_hook_comes_from_another_layer_file_with_the_same_layer_name() => UiThread.RunAsync(async () =>
    {
        var changed = EditorCorpus.PlayerHurt with { InjectionIndex = 9 };
        var project = new Project("Twins", @"C:\Game\Managed", null,
        [
            new Layer("custom", LayerRole.Base, false, null, [new Manifest(EditorCorpus.Main, [EditorCorpus.PlayerHurt], [], [])]),
            new Layer("custom", LayerRole.Custom, false, null, [new Manifest(EditorCorpus.Main, [changed], [], [])]),
        ]);
        var (_, shell) = await CreateAsync(project);
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        Assert.Equal(("custom-2.opj", "Overrides custom.opj"), (editor.LayerFileName, editor.OverrideText));

        editor.AskToDeleteCommand.Execute(null);
        Assert.StartsWith("Only the version in custom-2.opj is removed. The one in custom.opj applies again.", editor.DeleteNote, StringComparison.Ordinal);
        editor.DeleteCommand.Execute(null);

        var under = Assert.IsType<SimpleHookEditorViewModel>(Assert.Single(shell.Tabs).Content);
        Assert.NotSame(editor, under);
        Assert.True(editor.IsDetached);
        Assert.Equal(("custom.opj", (string?)null, 1), (under.LayerFileName, under.OverrideText, under.InjectionIndex));
    });

    [Fact]
    public Task The_flag_toggles_and_a_flagged_hook_says_why() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var changes = new List<string?>();
        editor.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.False(editor.IsFlagged);
        Assert.Null(editor.FlagReason);

        editor.ToggleFlagCommand.Execute(null);

        Assert.True(editor.IsFlagged);
        Assert.Equal("Manually flagged.", editor.FlagReason);
        Assert.True(Hook<SimpleHook>(session, editor.Id).Flagged);
        Assert.Contains(nameof(HookEditorViewModel.IsFlagged), changes);
        Assert.Contains(nameof(HookEditorViewModel.FlagReason), changes);

        editor.ToggleFlagCommand.Execute(null);

        Assert.False(editor.IsFlagged);
        Assert.Null(editor.FlagReason);
        Assert.Equal(2, UndoAll(session));
        Assert.False(editor.IsFlagged);
    });

    [Fact]
    public Task The_header_texts_name_the_method_the_assembly_and_what_the_flag_button_does() => UiThread.RunAsync(async () =>
    {
        var (_, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var changes = new List<string?>();
        editor.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.Equal($"{editor.Target} · {Hook<SimpleHook>(shell.Session, editor.Id).AssemblyName}", editor.TargetLine);
        Assert.Equal("Flag for review: a patch run skips it", editor.FlagLabel);

        editor.ToggleFlagCommand.Execute(null);

        Assert.Equal("Clear the flag: the position is right", editor.FlagLabel);
        Assert.Equal("Flagged for review", editor.FlagText);
        Assert.Contains(nameof(HookEditorViewModel.FlagLabel), changes);
        Assert.Contains(nameof(HookEditorViewModel.FlagText), changes);

        Assert.True(shell.ApplyEdit("Flag", project => HookEdits.SetFlag(project, editor.Id, true, "The method body changed.")));

        Assert.Equal("Flagged: The method body changed.", editor.FlagText);
    });

    [Fact]
    public Task Choosing_the_kind_of_the_hook_does_nothing_and_choosing_the_other_converts_it() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var changes = new List<string?>();
        editor.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.True(editor.IsSimpleKind);
        Assert.False(editor.IsModifyKind);
        Assert.True(editor.HasKindChoice);

        await editor.SelectKindCommand.ExecuteAsync(HookKind.Simple);

        Assert.False(session.CanUndo);
        // The view marked the part that was pressed: it is told to read the kind again.
        Assert.Contains(nameof(HookEditorViewModel.IsSimpleKind), changes);
        Assert.Contains(nameof(HookEditorViewModel.IsModifyKind), changes);

        _dialogs.ConfirmAnswer = false;
        await editor.SelectKindCommand.ExecuteAsync(HookKind.Modify);
        Assert.False(session.CanUndo);

        _dialogs.ConfirmAnswer = true;
        await editor.SelectKindCommand.ExecuteAsync(HookKind.Modify);
        _ = Assert.IsType<ModifyHookEditorViewModel>(shell.SelectedTab!.Content);
        Assert.False(Open<InitOxideHookViewModel>(shell, "InitOxide").HasKindChoice);
    });

    [Fact]
    public Task Flagging_keeps_what_is_typed_and_not_applied() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        editor.ArgumentString = "banana";
        editor.IsDeprecated = true;
        editor.RemovalDateText = "soon";

        editor.ToggleFlagCommand.Execute(null);

        Assert.True(Hook<SimpleHook>(session, editor.Id).Flagged);
        Assert.Equal("banana", editor.ArgumentString);
        Assert.True(editor.IsDeprecated);
        Assert.Equal("soon", editor.RemovalDateText);
        Assert.True(editor.HasPendingEdits);
    });

    // Types a description, an argument string and a removal date of which the last two cannot be applied, so that nothing of it is.
    private static void TypeWhatCannotBeApplied(SimpleHookEditorViewModel editor)
    {
        editor.Description = "typed and not applied";
        editor.ArgumentString = "banana";
        editor.IsDeprecated = true;
        editor.RemovalDateText = "soon";
    }

    private static void AssertStillTyped(EditorViewModel shell, SimpleHookEditorViewModel editor)
    {
        Assert.Same(editor, shell.Tabs.Single(tab => tab.HookId == editor.Id).Content);
        Assert.Equal("typed and not applied", editor.Description);
        Assert.Equal("banana", editor.ArgumentString);
        Assert.True(editor.IsDeprecated);
        Assert.Equal("soon", editor.RemovalDateText);
        Assert.True(editor.HasPendingEdits);
        Assert.True(editor.HasErrors);
    }

    [Fact]
    public Task Deleting_a_hook_keeps_what_is_typed_in_the_tab_of_a_hook_that_builds_on_it() => UiThread.RunAsync(async () =>
    {
        var chain = HookChains.Chain(3);
        var (session, shell) = await CreateAsync(HookChains.Project(chain));
        var later = Open<SimpleHookEditorViewModel>(shell, "B");
        TypeWhatCannotBeApplied(later);
        later.AskToDeleteCommand.Execute(null);
        Assert.Equal("The hook after it stays and will build on A.", later.DeleteNote);

        var first = Open<SimpleHookEditorViewModel>(shell, "A");
        first.AskToDeleteCommand.Execute(null);
        first.DeleteCommand.Execute(null);

        Assert.Null(Hook<SimpleHook>(session, later.Id).BaseHookName);
        AssertStillTyped(shell, later);
        Assert.Equal("The hook after it stays, and C becomes the first.", later.DeleteNote);

        Assert.True(session.Undo());

        Assert.Equal("A", Hook<SimpleHook>(session, later.Id).BaseHookName);
        AssertStillTyped(shell, later);
        Assert.Equal("The hook after it stays and will build on A.", later.DeleteNote);

        // The base the editor took over is the one an edit of it works on.
        Assert.True(session.Redo());
        later.ArgumentString = null;
        later.IsDeprecated = false;
        Assert.True(later.Commit());
        Assert.Null(Hook<SimpleHook>(session, later.Id).BaseHookName);
        Assert.Equal("typed and not applied", Hook<SimpleHook>(session, later.Id).Description);
    });

    [Fact]
    public Task A_flag_set_or_cleared_elsewhere_keeps_what_is_typed_and_shows_in_the_editor() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        TypeWhatCannotBeApplied(editor);

        Assert.True(shell.ApplyEdit("Flag", project => HookEdits.SetFlag(project, editor.Id, true, "The method body changed.")));

        Assert.Equal("Flagged: The method body changed.", editor.FlagText);
        AssertStillTyped(shell, editor);

        Assert.True(shell.ApplyEdit("Clear the flag", project => HookEdits.SetFlag(project, editor.Id, false)));

        Assert.False(editor.IsFlagged);
        AssertStillTyped(shell, editor);

        Assert.True(session.Undo());
        Assert.True(editor.IsFlagged);
        Assert.True(session.Undo());
        Assert.False(editor.IsFlagged);
        AssertStillTyped(shell, editor);
    });

    [Fact]
    public Task Deleting_a_hook_keeps_the_typed_rows_of_a_Modify_hook_that_builds_on_it() => UiThread.RunAsync(async () =>
    {
        var first = HookChains.On("A");
        var second = EditorCorpus.Modify("M", EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt) with { BaseHookName = "A", Order = 1, Instructions = [_load] };
        var (session, shell) = await CreateAsync(HookChains.Project(first, second));
        var later = Open<ModifyHookEditorViewModel>(shell, "M");
        var row = later.Instructions[0];
        row.OpCode = "banana";

        var earlier = Open<SimpleHookEditorViewModel>(shell, "A");
        earlier.AskToDeleteCommand.Execute(null);
        earlier.DeleteCommand.Execute(null);

        Assert.Null(Hook<ModifyHook>(session, later.Id).BaseHookName);
        Assert.Same(row, Assert.Single(later.Instructions));
        Assert.Equal("banana", row.OpCode);
        Assert.True(later.HasPendingEdits);
    });

    [Fact]
    public Task While_a_save_runs_delete_and_flag_are_refused_with_the_busy_message() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();
        var editor = Open<SimpleHookEditorViewModel>(shell, "OnPlayerHurt");
        var before = session.Project;
        var gate = new TaskCompletionSource();
        _picker.SaveGate = gate.Task;
        _picker.Answer(_temp.Combine("busy", "busy.opproj"));
        var saving = shell.SaveAsCommand.ExecuteAsync(null);
        Assert.True(shell.IsBusy);

        editor.ToggleFlagCommand.Execute(null);
        Assert.Equal("A save is in progress.", shell.Error);
        Assert.False(editor.IsFlagged);

        editor.AskToDeleteCommand.Execute(null);
        editor.DeleteCommand.Execute(null);
        Assert.Equal("A save is in progress.", shell.Error);
        Assert.Same(before, session.Project);
        Assert.True(editor.IsAskingToDelete);
        Assert.Single(shell.Tabs);

        gate.SetResult();
        await saving;
    });

    [Fact]
    public Task The_Initialize_Oxide_hook_is_neither_deleted_nor_flagged_while_it_is_read_only() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync(WithReadOnlyBaseLayer());
        var editor = Open<InitOxideHookViewModel>(shell, "InitOxide");
        var before = session.Project;

        Assert.False(editor.AskToDeleteCommand.CanExecute(null));
        Assert.False(editor.DeleteCommand.CanExecute(null));
        Assert.False(editor.ToggleFlagCommand.CanExecute(null));
        editor.AskToDeleteCommand.Execute(null);
        editor.ToggleFlagCommand.Execute(null);

        Assert.False(editor.IsAskingToDelete);
        Assert.Same(before, session.Project);
    });

    [Fact]
    public Task The_shell_asks_to_delete_and_flags_a_hook_in_its_tab() => UiThread.RunAsync(async () =>
    {
        var (session, shell) = await CreateAsync();

        shell.ToggleHookFlagCommand.Execute(EditorCorpus.PlayerHurt.Id);
        var editor = Assert.IsType<SimpleHookEditorViewModel>(shell.SelectedTab!.Content);
        Assert.True(editor.IsFlagged);

        shell.AskToDeleteHookCommand.Execute(EditorCorpus.EntitySpawned.Id);
        var other = Assert.IsType<SimpleHookEditorViewModel>(shell.SelectedTab!.Content);
        Assert.Equal(EditorCorpus.EntitySpawned.Id, other.Id);
        Assert.True(other.IsAskingToDelete);

        // A hook the project does not have is ignored, also while another tab is in front.
        var before = session.Project;
        shell.ToggleHookFlagCommand.Execute(new HookId("nothing"));
        shell.AskToDeleteHookCommand.Execute(new HookId("nothing"));
        Assert.Same(before, session.Project);
    });

    /// <summary>
    /// A dialog service that holds <see cref="IDialogService.PromptConvertAsync"/> until a gate opens.
    /// </summary>
    private sealed class GatedDialogs(FakeDialogService inner, Task<bool> gate, Action asked) : IDialogService
    {
        public ValueTask<bool> ConfirmAsync(string title, string message, string accept, string cancel, ConfirmDefault defaultChoice = ConfirmDefault.Accept) => inner.ConfirmAsync(title, message, accept, cancel);

        public ValueTask<SaveChoice> AskToSaveAsync(string documentName) => inner.AskToSaveAsync(documentName);

        public async ValueTask<bool> PromptConvertAsync(ConvertDialogViewModel dialog)
        {
            asked();

            return await gate;
        }

        public ValueTask ShowErrorAsync(string title, string message) => inner.ShowErrorAsync(title, message);

        public ValueTask ShowDetailsAsync(string title, string message, IReadOnlyList<string> details) => inner.ShowDetailsAsync(title, message, details);

        public ValueTask<bool> ConfirmDetailsAsync(string title, string message, IReadOnlyList<string> details, string accept, string cancel) =>
            inner.ConfirmDetailsAsync(title, message, details, accept, cancel);
    }
}
