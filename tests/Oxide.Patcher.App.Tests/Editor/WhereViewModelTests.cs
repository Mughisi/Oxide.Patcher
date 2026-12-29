using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// "Where" of a hook editor (the line or the number, the arrows, the side of a line, "Move hook here" for what is selected in the code pane) and the rows of "In scope here" that add themselves to the argument string.
/// </summary>
public sealed class WhereViewModelTests : IDisposable
{
    private const string _behindReason = "The number counts the method with the earlier hooks applied, which the code shown does not include yet.";
    private const string _here = "The hook is here already.";

    private const string _source = """
        namespace Game
        {
            public class Player
            {
                public int Health;

                public int Heal(int amount)
                {
                    Health += amount;
                    if (Health > 100)
                    {
                        Health = 100;
                    }
                    Health++;
                    return Health;
                }
            }
        }
        """;

    // A statement a switch jumps to takes no hook, and the switch begins with what closes the "if" before it.
    private const string _jumps = """
        namespace Game
        {
            public class Player
            {
                public int Health;

                public int Heal(int amount)
                {
                    if (Health < 0)
                    {
                        return 0;
                    }
                    switch (amount)
                    {
                        case 0: Health = 10; break;
                        case 1: Health = 21; break;
                        case 2: Health = 32; break;
                        case 3: Health = 43; break;
                    }
                    Health += amount;
                    return Health;
                }
            }
        }
        """;

    private readonly TempDirectory _temp = new();
    private readonly GameCodeService _code = new();
    private readonly GameAssemblyService _assemblies = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly List<IDisposable> _disposables = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        _code.Dispose();
        _assemblies.Dispose();
        _temp.Dispose();
    }

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    private static SimpleHook Hook(string name, int index, IndexBase indexBase = IndexBase.Original, int order = 0) =>
        CorpusGame.Simple(name, CorpusGame.Heal, index) with { IndexBase = indexBase, Order = order, HookName = name };

    private string WriteGame(string source = _source)
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        File.WriteAllBytes(Path.Combine(folder, CorpusGame.AssemblyFile), CorpusCompiler.Compile(source, "Game", FakeOxideCore.Build()));

        return folder;
    }

    private async Task<DecompiledMethod> CodeOfAsync(string folder)
    {
        var result = await _code.DecompileAsync(folder, new MethodKey(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal), Token);
        Assert.Equal(DecompileOutcome.Ok, result.Outcome);

        return result.Method!;
    }

    /// <summary>
    /// The lines a hook can go to, with the instruction "Hook here" would give each.
    /// </summary>
    private static List<(int Line, int Index, string Text)> StopsOf(DecompiledMethod code, MethodCodeViewModel pane)
    {
        var lines = code.Text.Split('\n');
        var stops = new List<(int, int, string)>();
        for (var line = 1; line <= code.LineCount; line++)
        {
            if (HookCodeMapper.InstructionIndexForLine(code, pane.Il.Instructions, line) is { } index)
            {
                stops.Add((line, index, lines[line - 1].Trim()));
            }
        }

        return stops;
    }

    private async Task<(ProjectSession Session, SimpleHookEditorViewModel Editor, List<(int Line, int Index, string Text)> Stops)> OpenAsync(string edited, params Func<DecompiledMethod, List<(int Line, int Index, string Text)>, SimpleHook>[] hooks)
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder);

        // The stops need the instructions, which a viewer of the method has.
        var probe = new Project("Code", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [], [], [])])]);
        var probeSession = await EditorCorpus.OpenAsync(_temp, probe, "probe", Token);
        using var viewer = MethodCodeViewModel.ForMethod(new MethodKey(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal), probeSession, _code, _assemblies);
        await viewer.LoadCommand.ExecuteAsync(null);
        var stops = StopsOf(code, viewer);
        Assert.True(stops.Count >= 4, $"Only {stops.Count} lines of the sample take a hook:\n{code.Text}");

        var definitions = hooks.Select(make => (HookDefinition)make(code, stops)).ToArray();
        var project = new Project("Code", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [.. definitions], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "project", Token);
        if (session.Project.TargetDirectory != folder)
        {
            session.Apply("game folder", p => p with { TargetDirectory = folder });
        }

        var editor = Editor(session, definitions.Single(hook => hook.Name == edited).Id, withCode: true);
        await editor.OriginalCode!.LoadCommand.ExecuteAsync(null);

        return (session, editor, stops);
    }

    private SimpleHookEditorViewModel Editor(ProjectSession session, HookId id, bool withCode)
    {
        var shell = new EditorViewModel(session, _dialogs, new FakeFilePickerService(), new FakeWindowService(), new FakeGameAssemblyService(), new FakePatchRunner());
        _disposables.Add(shell);
        var editor = new SimpleHookEditorViewModel(id, session, shell.ApplyEdit, _dialogs)
        {
            OriginalCode = withCode ? MethodCodeViewModel.ForHook(id, session, _code, _assemblies) : null,
        };
        _disposables.Add(editor);

        return editor;
    }

    private static SimpleHook HookOf(ProjectSession session, string name) =>
        session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).OfType<SimpleHook>().Single(hook => hook.Name == name);

    // ------------------------------------------------------------------------------------------------------------------------ where

    // The sample is compiled for debugging: instruction 0 is the brace that opens the method, and the first line starts at 1.
    private const int _first = 1;

    private static string LineNote(int index) => $"Before this statement, at IL #{index}.";

    private static string Hinted(string note) => note + " Use the arrows, or Move hook here on a code line or IL row.";

    private static string ByNumber(string note) => note + " Use the arrows, click the number to type it, or Move hook here on a code line or IL row.";

    /// <summary>
    /// The line of the decompiled code that starts with a text.
    /// </summary>
    private static int LineOf(MethodCodeViewModel pane, string start)
    {
        var line = Array.FindIndex(pane.Text.Split('\n'), text => text.Trim().StartsWith(start, StringComparison.Ordinal)) + 1;
        Assert.True(line > 0, $"No line starts with '{start}':\n{pane.Text}");

        return line;
    }

    private static StatementSpan StatementOn(MethodCodeViewModel pane, string start) => pane.Decompiled!.StatementAtLine(LineOf(pane, start))!;

    private async Task<(ProjectSession Session, ModifyHookEditorViewModel Editor, string Folder)> OpenModifyAsync(int index, IndexBase indexBase = IndexBase.Original, int removed = 0, string source = _source, params HookDefinition[] earlier)
    {
        var folder = WriteGame(source);
        var hook = EditorCorpus.Modify("OnChange", CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal) with { InjectionIndex = index, IndexBase = indexBase, RemoveCount = removed, Order = 1 };
        var project = new Project("Code", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [.. earlier, hook], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "modify", Token);
        if (session.Project.TargetDirectory != folder)
        {
            session.Apply("game folder", p => p with { TargetDirectory = folder });
        }

        var shell = new EditorViewModel(session, _dialogs, new FakeFilePickerService(), new FakeWindowService(), new FakeGameAssemblyService(), new FakePatchRunner());
        _disposables.Add(shell);
        var editor = new ModifyHookEditorViewModel(hook.Id, session, shell.ApplyEdit, _dialogs) { OriginalCode = MethodCodeViewModel.ForHook(hook.Id, session, _code, _assemblies) };
        _disposables.Add(editor);
        await editor.OriginalCode!.LoadCommand.ExecuteAsync(null);

        return (session, editor, folder);
    }

    private static ModifyHook ModifyOf(ProjectSession session) =>
        session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).OfType<ModifyHook>().Single();

    [Fact]
    public Task The_arrows_are_disabled_while_the_code_is_still_loading() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var hook = Hook("OnHeal", _first);
        var project = new Project("Code", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [hook], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "loading", Token);
        if (session.Project.TargetDirectory != folder)
        {
            session.Apply("game folder", p => p with { TargetDirectory = folder });
        }

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new FakeGameCodeService
        {
            OnDecompileAsync = async (game, key, ct) =>
            {
                await release.Task;

                return await _code.DecompileAsync(game, key, ct);
            },
        };
        var shell = new EditorViewModel(session, _dialogs, new FakeFilePickerService(), new FakeWindowService(), new FakeGameAssemblyService(), new FakePatchRunner());
        _disposables.Add(shell);
        var editor = new SimpleHookEditorViewModel(hook.Id, session, shell.ApplyEdit, _dialogs) { OriginalCode = MethodCodeViewModel.ForHook(hook.Id, session, slow, _assemblies) };
        _disposables.Add(editor);
        var pane = editor.OriginalCode!;

        var load = pane.LoadCommand.ExecuteAsync(null);
        for (var i = 0; i < 1000 && pane.Il.State != MethodListingState.Ready; i++)
        {
            await Task.Delay(10, Token);
        }

        // The instructions are there, the lines are not: an arrow would step one instruction where it is about to step one statement.
        Assert.Equal((CodeViewState.Loading, MethodListingState.Ready), (pane.State, pane.Il.State));
        Assert.False(editor.Where.PreviousCommand.CanExecute(null));
        Assert.False(editor.Where.NextCommand.CanExecute(null));

        release.SetResult();
        await load;
        Assert.True(editor.Where.ShowsLine);
        Assert.True(editor.Where.NextCommand.CanExecute(null));
    });

    // ------------------------------------------------------------------------------------------------------------------------ by line

    [Fact]
    public Task Where_names_the_line_and_its_statement() => UiThread.RunAsync(async () =>
    {
        var (session, editor, stops) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[0].Index));

        Assert.True(editor.Where.ShowsLine);
        Assert.Equal($"line {stops[0].Line}", editor.Where.PositionText);
        Assert.Equal(stops[0].Text, editor.Where.TargetText);
        Assert.Equal(Hinted(LineNote(stops[0].Index)), editor.Where.Note);
        Assert.Equal("Previous statement", editor.Where.PreviousName);
        Assert.True(editor.Where.HasSideChoice);
        Assert.Equal(InsertSide.Before, editor.Where.Side);
        Assert.True(editor.Where.CanInsertAfter);

        // The code pane shows the line, with the whole block of its instructions.
        var pane = editor.OriginalCode!;
        var statement = StatementOn(pane, stops[0].Text);
        Assert.Equal(stops[0].Line, pane.SelectedLine);
        Assert.Equal((statement.InstructionStart, statement.InstructionEnd - 1), pane.HighlightedIlIndexes);

        // Opening changes nothing.
        Assert.False(editor.HasPendingEdits);
        Assert.False(session.CanUndo);
    });

    [Fact]
    public Task The_arrows_of_the_Initialize_Oxide_hook_move_it_and_it_has_no_side_to_choose() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var init = EditorCorpus.InitOxide("InitOxide", CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal) with { InjectionIndex = 0, IndexBase = IndexBase.Original };
        var project = new Project("Code", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [init], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "init", Token);
        if (session.Project.TargetDirectory != folder)
        {
            session.Apply("game folder", p => p with { TargetDirectory = folder });
        }

        var shell = new EditorViewModel(session, _dialogs, new FakeFilePickerService(), new FakeWindowService(), new FakeGameAssemblyService(), new FakePatchRunner());
        _disposables.Add(shell);
        var editor = new InitOxideHookViewModel(init.Id, session, shell.ApplyEdit, _dialogs) { OriginalCode = MethodCodeViewModel.ForHook(init.Id, session, _code, _assemblies) };
        _disposables.Add(editor);
        await editor.OriginalCode!.LoadCommand.ExecuteAsync(null);
        Assert.True(editor.Where.ShowsLine);
        Assert.False(editor.Where.HasSideChoice);
        Assert.DoesNotContain("after", editor.Where.Note, StringComparison.Ordinal);

        editor.Where.NextCommand.Execute(null);

        var moved = Assert.IsType<InitOxideHook>(HookEdits.Find(session.Project, init.Id)!.Value.Hook);
        Assert.True(moved.InjectionIndex > 0);
        Assert.Equal(moved.InjectionIndex, editor.InjectionIndex);

        var pane = editor.OriginalCode!;
        pane.SelectLineCommand.Execute(LineOf(pane, "Health++;"));
        editor.OriginalCode!.HookAtSelectionCommand.Execute(null);

        var taken = Assert.IsType<InitOxideHook>(HookEdits.Find(session.Project, init.Id)!.Value.Hook);
        Assert.Equal(HookCodeMapper.InstructionIndexForLine(pane.Decompiled!, pane.Il.Instructions, LineOf(pane, "Health++;")), taken.InjectionIndex);
    });

    [Fact]
    public Task A_hook_in_the_middle_of_a_statement_says_so_and_nothing_moves_until_it_is_asked_to() => UiThread.RunAsync(async () =>
    {
        var (session, editor, stops) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[0].Index + 1));

        Assert.True(editor.Where.ShowsLine);
        Assert.Equal($"line {stops[0].Line}", editor.Where.PositionText);
        Assert.Equal(Hinted($"At IL #{stops[0].Index + 1}, in the middle of line {stops[0].Line}."), editor.Where.Note);
        Assert.Null(editor.Where.Side);

        // Looking at the line it is on moves nothing; the button would take it to the start of that line.
        editor.OriginalCode!.SelectLineCommand.Execute(stops[0].Line);
        Assert.False(session.CanUndo);
        Assert.True(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));

        editor.Where.PreviousCommand.Execute(null);

        Assert.Equal(stops[0].Index, HookOf(session, "OnHeal").InjectionIndex);
        Assert.Equal(InsertSide.Before, editor.Where.Side);
    });

    [Fact]
    public Task The_side_choice_of_a_hook_in_the_middle_of_a_statement_takes_it_to_that_side() => UiThread.RunAsync(async () =>
    {
        var (session, editor, stops) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[0].Index + 1));

        editor.Where.Side = InsertSide.Before;

        Assert.Equal(stops[0].Index, HookOf(session, "OnHeal").InjectionIndex);
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);

        editor.Where.Side = InsertSide.After;

        Assert.Equal(StatementOn(editor.OriginalCode!, stops[0].Text).AfterInstruction, HookOf(session, "OnHeal").InjectionIndex);
        Assert.Equal(InsertSide.After, editor.Where.Side);
    });

    [Fact]
    public Task The_arrows_move_to_the_next_statement_that_takes_a_hook_and_stop_at_the_ends() => UiThread.RunAsync(async () =>
    {
        // The base is the legacy one, which a first hook on the method can be placed with: the arrows leave it as it is.
        var (session, editor, stops) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[0].Index, IndexBase.Modified));
        var before = session.Project;
        Assert.False(editor.Where.PreviousCommand.CanExecute(null));
        Assert.True(editor.Where.NextCommand.CanExecute(null));

        // A field that is typed and not applied stays typed.
        editor.ArgumentString = "banana";

        for (var step = 1; step < stops.Count; step++)
        {
            editor.Where.NextCommand.Execute(null);

            Assert.Equal(stops[step].Index, HookOf(session, "OnHeal").InjectionIndex);
            Assert.Equal(stops[step].Index, editor.InjectionIndex);
            Assert.Equal(IndexBase.Modified, HookOf(session, "OnHeal").IndexBase);
            Assert.Equal($"line {stops[step].Line}", editor.Where.PositionText);
            Assert.Equal(stops[step].Text, editor.Where.TargetText);
            Assert.Equal(stops[step].Line, editor.OriginalCode!.SelectedLine);
        }

        Assert.False(editor.Where.NextCommand.CanExecute(null));
        Assert.True(editor.Where.PreviousCommand.CanExecute(null));
        Assert.Equal("banana", editor.ArgumentString);
        Assert.Null(HookOf(session, "OnHeal").ArgumentString);

        editor.Where.PreviousCommand.Execute(null);
        Assert.Equal(stops[^2].Index, HookOf(session, "OnHeal").InjectionIndex);

        // Each step is one undo step.
        for (var step = 0; step < stops.Count; step++)
        {
            Assert.True(session.Undo());
        }

        Assert.False(session.CanUndo);
        Assert.Same(before, session.Project);
        Assert.Equal($"line {stops[0].Line}", editor.Where.PositionText);
    });

    // ------------------------------------------------------------------------------------------------------------------------ before and after

    [Fact]
    public Task Insert_after_stores_the_instruction_that_follows_the_statement_as_one_edit() => UiThread.RunAsync(async () =>
    {
        var (session, editor, stops) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[0].Index));
        var pane = editor.OriginalCode!;
        var after = StatementOn(pane, stops[0].Text).AfterInstruction;
        Assert.Equal(stops[1].Index, after);
        var told = new List<string?>();
        editor.Where.PropertyChanged += (_, e) => told.Add(e.PropertyName);

        editor.Where.Side = InsertSide.After;

        Assert.Equal(after, HookOf(session, "OnHeal").InjectionIndex);
        Assert.Equal(InsertSide.After, editor.Where.Side);
        Assert.Contains(nameof(WhereViewModel.Side), told);
        Assert.Equal($"line {stops[0].Line}", editor.Where.PositionText);
        Assert.Equal(stops[0].Text, editor.Where.TargetText);
        Assert.Equal(Hinted($"After this statement, at IL #{after}."), editor.Where.Note);
        Assert.Equal(stops[0].Line, pane.SelectedLine);

        // Undo and redo take the hook there and back, each time read as it was chosen.
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
        Assert.Equal(InsertSide.Before, editor.Where.Side);
        Assert.True(session.Redo());
        Assert.Equal(InsertSide.After, editor.Where.Side);
        Assert.Equal($"line {stops[0].Line}", editor.Where.PositionText);

        // Only the index is stored: an editor opened later reads the place as before the line that starts there.
        var later = Editor(session, editor.Id, withCode: true);
        await later.OriginalCode!.LoadCommand.ExecuteAsync(null);
        Assert.Equal($"line {stops[1].Line}", later.Where.PositionText);
        Assert.Equal(InsertSide.Before, later.Where.Side);

        editor.Where.Side = InsertSide.Before;

        Assert.Equal(stops[0].Index, HookOf(session, "OnHeal").InjectionIndex);
        Assert.Equal(InsertSide.Before, editor.Where.Side);
    });

    [Theory]
    [InlineData("if (", "it heads a condition")]
    [InlineData("return ", "it jumps or returns")]
    public Task Insert_after_is_refused_where_it_would_be_another_place(string start, string why) => UiThread.RunAsync(async () =>
    {
        var (session, editor, stops) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s.Single(stop => stop.Text.StartsWith(start, StringComparison.Ordinal)).Index));
        var stop = stops.Single(s => s.Text.StartsWith(start, StringComparison.Ordinal));

        Assert.Equal($"line {stop.Line}", editor.Where.PositionText);
        Assert.True(editor.Where.HasSideChoice);
        Assert.False(editor.Where.CanInsertAfter);
        Assert.Contains(why, editor.Where.InsertAfterHelp, StringComparison.Ordinal);
        Assert.Equal(Hinted($"{LineNote(stop.Index)} {editor.Where.InsertAfterHelp}"), editor.Where.Note);

        editor.Where.Side = InsertSide.After;

        Assert.Equal(InsertSide.Before, editor.Where.Side);
        Assert.False(session.CanUndo);
    });

    // The instruction after a then-branch is the jump over the else: no line starts there, so an editor that did not choose it can still say what the place is.
    private const string _branches = """
        namespace Game
        {
            public class Player
            {
                public int Health;

                public int Heal(int amount)
                {
                    if (amount > 0)
                    {
                        Health += amount;
                    }
                    else
                    {
                        Health--;
                    }
                    Health++;
                    return Health;
                }
            }
        }
        """;

    [Fact]
    public Task A_place_after_a_line_that_starts_no_line_reads_after_it_when_it_is_opened() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame(_branches);
        var code = await CodeOfAsync(folder);
        var line = Array.FindIndex(code.Text.Split('\n'), static text => text.Trim() == "Health += amount;") + 1;
        var after = code.StatementAtLine(line)!.AfterInstruction!.Value;
        var hook = Hook("OnHeal", after);
        var project = new Project("Code", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [hook], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "branches", Token);
        if (session.Project.TargetDirectory != folder)
        {
            session.Apply("game folder", p => p with { TargetDirectory = folder });
        }

        var editor = Editor(session, hook.Id, withCode: true);
        await editor.OriginalCode!.LoadCommand.ExecuteAsync(null);

        Assert.Equal($"line {line}", editor.Where.PositionText);
        Assert.Equal(InsertSide.After, editor.Where.Side);
        Assert.Equal(Hinted($"After this statement, at IL #{after}."), editor.Where.Note);
    });

    [Fact]
    public Task The_arrows_keep_the_side_where_the_line_offers_it() => UiThread.RunAsync(async () =>
    {
        var (session, editor, stops) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[0].Index));
        var pane = editor.OriginalCode!;
        int? After(string start) => StatementOn(pane, start).AfterInstruction;
        var increment = stops.Single(static stop => stop.Text == "Health++;");
        editor.Where.Side = InsertSide.After;

        // On to the "if", which has no place after it: in front of it, which is the same instruction.
        editor.Where.NextCommand.Execute(null);
        Assert.Equal($"line {stops[1].Line}", editor.Where.PositionText);
        Assert.Equal(InsertSide.Before, editor.Where.Side);

        // And back after the first line.
        editor.Where.Side = InsertSide.Before;
        editor.Where.PreviousCommand.Execute(null);
        Assert.Equal(stops[0].Index, HookOf(session, "OnHeal").InjectionIndex);

        while (editor.Where.PositionText != $"line {increment.Line}")
        {
            editor.Where.NextCommand.Execute(null);
        }

        editor.Where.Side = InsertSide.After;
        Assert.Equal(After("Health++;"), HookOf(session, "OnHeal").InjectionIndex);
        editor.Where.PreviousCommand.Execute(null);

        // The line before it has a place after it too: the side stays.
        Assert.Equal(InsertSide.After, editor.Where.Side);
        Assert.Equal($"line {stops[^3].Line}", editor.Where.PositionText);
        Assert.Equal(After(stops[^3].Text), HookOf(session, "OnHeal").InjectionIndex);
    });

    // ------------------------------------------------------------------------------------------------------------------------ "Move hook here"

    [Fact]
    public Task Selecting_moves_nothing_and_Move_hook_here_takes_the_hook_to_the_selection_as_one_edit() => UiThread.RunAsync(async () =>
    {
        var (session, editor, stops) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[0].Index));
        var pane = editor.OriginalCode!;
        var increment = stops.Single(static stop => stop.Text == "Health++;");

        // The line of the hook is the selected one when the editor opens: there is nothing to move.
        Assert.False(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
        Assert.Equal(_here, editor.OriginalCode!.LineOffer!.Help);

        var told = 0;
        editor.OriginalCode!.HookAtSelectionCommand.CanExecuteChanged += (_, _) => told++;
        pane.SelectLineCommand.Execute(increment.Line);
        pane.SelectIlRowCommand.Execute(pane.Il.Rows[increment.Index]);

        Assert.False(session.CanUndo);
        Assert.True(told > 0);
        Assert.True(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
        Assert.Equal("Move this hook here", editor.OriginalCode!.LineOffer!.Help);

        editor.OriginalCode!.HookAtSelectionCommand.Execute(null);

        Assert.Equal(increment.Index, HookOf(session, "OnHeal").InjectionIndex);
        Assert.Equal($"line {increment.Line}", editor.Where.PositionText);
        Assert.Equal(_here, editor.OriginalCode!.LineOffer!.Help);
        Assert.False(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
        Assert.Equal($"line {stops[0].Line}", editor.Where.PositionText);

        // Another instruction of the statement selects its line, and is no place itself.
        pane.SelectIlRowCommand.Execute(pane.Il.Rows[increment.Index + 1]);
        Assert.False(pane.HookAtSelectionCommand.CanExecute(null));
        Assert.Equal($"Halfway through line {increment.Line}", pane.RowOffer!.Help);
        pane.HookAtLineCommand.Execute(increment.Line);
        Assert.Equal(increment.Index, HookOf(session, "OnHeal").InjectionIndex);
    });

    [Fact]
    public Task Move_hook_here_says_why_it_cannot_move() => UiThread.RunAsync(async () =>
    {
        var (session, editor, _) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[0].Index));
        var pane = editor.OriginalCode!;

        // A brace is no place: the button's tooltip says the pane's reason.
        pane.SelectLineCommand.Execute(2);
        Assert.NotNull(pane.HookHereNote);
        Assert.False(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
        Assert.Equal(pane.HookHereNote, editor.OriginalCode!.LineOffer!.Help);

        pane.SelectLineCommand.Execute(0);
        Assert.False(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
        Assert.Equal("Select a line or an instruction first.", editor.OriginalCode!.LineOffer!.Help);

        editor.OriginalCode!.HookAtSelectionCommand.Execute(null);
        Assert.False(session.CanUndo);
    });

    [Fact]
    public Task Move_hook_here_honours_insert_after() => UiThread.RunAsync(async () =>
    {
        var (session, editor, stops) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[0].Index));
        var pane = editor.OriginalCode!;
        var increment = stops.Single(static stop => stop.Text == "Health++;");
        editor.Where.Side = InsertSide.After;

        // The condition has no place after it.
        pane.SelectLineCommand.Execute(LineOf(pane, "if ("));
        Assert.False(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
        Assert.Equal(StatementOn(pane, "if (").NoAfterReason, editor.OriginalCode!.LineOffer!.Help);

        pane.SelectLineCommand.Execute(increment.Line);
        Assert.Equal("Move this hook to after this line", editor.OriginalCode!.LineOffer!.Help);
        editor.OriginalCode!.HookAtSelectionCommand.Execute(null);

        Assert.Equal(StatementOn(pane, "Health++;").AfterInstruction, HookOf(session, "OnHeal").InjectionIndex);
        Assert.Equal(InsertSide.After, editor.Where.Side);
        Assert.Equal($"line {increment.Line}", editor.Where.PositionText);
        Assert.Equal(_here, editor.OriginalCode!.LineOffer!.Help);
    });

    [Fact]
    public Task Ctrl_Enter_on_a_line_moves_the_hook_and_nothing_beside_a_hook_makes_another() => UiThread.RunAsync(async () =>
    {
        var (session, editor, stops) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[0].Index));
        var pane = editor.OriginalCode!;
        var asked = 0;
        pane.HookRequested += (_, _) => asked++;

        pane.HookAtLineCommand.Execute(stops[1].Line);

        Assert.Equal(stops[1].Index, HookOf(session, "OnHeal").InjectionIndex);
        Assert.Equal(0, asked);
        Assert.False(pane.HookHereCommand.CanExecute(null));
        Assert.False(pane.HookMethodCommand.CanExecute(null));
        pane.HookHereCommand.Execute(null);
        pane.HookMethodCommand.Execute(null);
        Assert.Equal(0, asked);
        Assert.Equal(stops[1].Index, HookOf(session, "OnHeal").InjectionIndex);
    });

    [Fact]
    public Task A_move_picked_in_the_IL_does_not_scroll_the_IL() => UiThread.RunAsync(async () =>
    {
        var (_, editor, stops) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[0].Index));
        var pane = editor.OriginalCode!;
        var scrolled = new List<int>();
        pane.SelectIlRowCommand.Execute(pane.Il.Rows[stops[2].Index]);
        pane.Il.ScrollToIndex += (_, index) => scrolled.Add(index);

        editor.OriginalCode!.HookAtSelectionCommand.Execute(null);

        Assert.Equal(stops[2].Index, pane.Il.InjectionIndex);
        Assert.Empty(scrolled);

        // Any other move shows where the hook went.
        editor.Where.NextCommand.Execute(null);
        Assert.Contains(stops[3].Index, scrolled);
    });

    [Fact]
    public Task A_read_only_hook_cannot_be_moved_here() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var project = new Project("Code", folder, null, [new Layer("base", LayerRole.Base, true, "build-1", [new Manifest(CorpusGame.AssemblyFile, [Hook("OnHeal", _first)], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "readonly", Token);
        if (session.Project.TargetDirectory != folder)
        {
            session.Apply("game folder", p => p with { TargetDirectory = folder });
        }

        var editor = Editor(session, session.Project.Layers[0].Manifests[0].Hooks[0].Id, withCode: true);
        await editor.OriginalCode!.LoadCommand.ExecuteAsync(null);
        var pane = editor.OriginalCode!;
        pane.SelectLineCommand.Execute(LineOf(pane, "Health++;"));

        Assert.True(editor.IsReadOnly);
        Assert.False(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
        Assert.Equal("This hook cannot be changed.", editor.OriginalCode!.LineOffer!.Help);
    });

    [Fact]
    public Task Beside_an_IL_hook_a_line_moves_the_hook_too() => UiThread.RunAsync(async () =>
    {
        var (session, editor, _) = await OpenModifyAsync(0);
        var pane = editor.OriginalCode!;
        var asked = 0;
        pane.HookRequested += (_, _) => asked++;

        pane.HookAtLineCommand.Execute(LineOf(pane, "Health++;"));

        Assert.Equal(0, asked);
        Assert.Equal(StatementOn(pane, "Health++;").EntryInstruction, ModifyOf(session).InjectionIndex);
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
    });

    // ------------------------------------------------------------------------------------------------------------------------ by number

    [Fact]
    public Task The_IL_hook_is_shown_by_number_and_its_arrows_move_one_instruction() => UiThread.RunAsync(async () =>
    {
        var (session, editor, _) = await OpenModifyAsync(_first);
        var pane = editor.OriginalCode!;
        var line = LineOf(pane, "Health += amount;");
        var count = pane.Il.Rows.Length;

        Assert.True(editor.Where.IsNumbered);
        Assert.False(editor.Where.ShowsLine);
        Assert.False(editor.Where.HasSideChoice);
        Assert.Equal($"#{_first}", editor.Where.PositionText);
        Assert.Equal($"{pane.Il.Rows[_first].OpCode} {pane.Il.Rows[_first].ShortOperand}".TrimEnd(), editor.Where.TargetText);
        Assert.Equal(ByNumber($"Before this instruction, at the start of line {line}."), editor.Where.Note);
        Assert.Equal("Next instruction", editor.Where.NextName);
        Assert.False(session.CanUndo);

        editor.Where.PreviousCommand.Execute(null);
        Assert.Equal(0, ModifyOf(session).InjectionIndex);
        Assert.False(editor.Where.PreviousCommand.CanExecute(null));
        editor.Where.NextCommand.Execute(null);
        editor.Where.NextCommand.Execute(null);

        Assert.Equal(_first + 1, ModifyOf(session).InjectionIndex);
        Assert.Equal(ByNumber($"Before this instruction, in the middle of line {line}."), editor.Where.Note);

        editor.InjectionIndexText = $"{count - 1}";
        Assert.True(editor.Commit());
        Assert.False(editor.Where.NextCommand.CanExecute(null));
        Assert.True(editor.Where.PreviousCommand.CanExecute(null));
    });

    [Fact]
    public Task By_number_only_a_position_past_a_statements_entry_is_in_the_middle_of_its_line() => UiThread.RunAsync(async () =>
    {
        var (session, editor, folder) = await OpenModifyAsync(0, source: _jumps);
        var code = await CodeOfAsync(folder);
        var target = code.Statements.First(static statement => statement.NoEntryReason?.Contains("switch", StringComparison.Ordinal) == true);
        var late = code.Statements.First(static statement => statement.EntryInstruction > statement.InstructionStart);
        var inner = code.Statements.First(static statement => statement.EntryInstruction is { } entry && statement.InstructionEnd > entry + 1);
        void MoveTo(int index) => session.Apply("move", p => HookEdits.UpdateModify(p, editor.Id, h => h with { InjectionIndex = index }));

        // The first instruction of a statement that takes no hook: not its middle, and the reason is said.
        MoveTo(target.InstructionStart);
        Assert.Equal(ByNumber($"Before this instruction, on line {target.StartLine}. {target.NoEntryReason}"), editor.Where.Note);

        MoveTo(late.InstructionStart);
        Assert.Equal(
            ByNumber($"Before this instruction, on line {late.StartLine}. The hook is in front of instructions of the code before this statement, so it may not run exactly when the statement starts."),
            editor.Where.Note);

        MoveTo(inner.EntryInstruction!.Value + 1);
        Assert.Equal(ByNumber($"Before this instruction, in the middle of line {inner.StartLine}."), editor.Where.Note);

        MoveTo(inner.EntryInstruction.Value);
        Assert.Equal(ByNumber($"Before this instruction, at the start of line {inner.StartLine}."), editor.Where.Note);
    });

    [Theory]
    [InlineData(1, "Replaces this instruction")]
    [InlineData(3, "Replaces 3 instructions from this one")]
    public Task An_IL_hook_that_removes_instructions_says_that_it_replaces_them(int removed, string what) => UiThread.RunAsync(async () =>
    {
        var (_, editor, _) = await OpenModifyAsync(_first, removed: removed);

        Assert.Equal(ByNumber($"{what}, at the start of line {LineOf(editor.OriginalCode!, "Health += amount;")}."), editor.Where.Note);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_hook_that_counts_earlier_hooks_is_moved_by_number(bool modify) => UiThread.RunAsync(async () =>
    {
        HookEditorViewModel editor;
        ProjectSession session;
        Func<(int, IndexBase)> stored;
        if (modify)
        {
            var (opened, typed, _) = await OpenModifyAsync(4, IndexBase.Modified, earlier: Hook("OnFirst", 0));
            (session, editor) = (opened, typed);
            stored = () => (ModifyOf(session).InjectionIndex, ModifyOf(session).IndexBase);
        }
        else
        {
            var (opened, typed, _) = await OpenAsync("OnSecond", (_, s) => Hook("OnFirst", s[0].Index), (_, _) => Hook("OnSecond", 4, IndexBase.Modified, order: 1));
            (session, editor) = (opened, typed);
            stored = () => (HookOf(session, "OnSecond").InjectionIndex, HookOf(session, "OnSecond").IndexBase);
        }

        Assert.True(editor.Where.IsNumbered);
        Assert.False(editor.Where.HasSideChoice);
        Assert.Equal("#4", editor.Where.PositionText);
        Assert.Equal("The index counts instructions that earlier hooks added, so it has no place in the original code.", editor.Where.TargetText);
        Assert.Equal(_behindReason + " Use the arrows, or click the number to type it.", editor.Where.Note);
        Assert.False(session.CanUndo);

        editor.Where.NextCommand.Execute(null);
        Assert.Equal((5, IndexBase.Modified), stored());
        editor.Where.PreviousCommand.Execute(null);
        editor.Where.PreviousCommand.Execute(null);
        Assert.Equal((3, IndexBase.Modified), stored());

        // Past the original body, where such an index can properly be: back by one, never a jump, and never further out.
        editor.InjectionIndexText = "500";
        Assert.True(editor.Commit());
        Assert.False(editor.Where.NextCommand.CanExecute(null));
        editor.Where.PreviousCommand.Execute(null);
        Assert.Equal((499, IndexBase.Modified), stored());
        editor.InjectionIndexText = "0";
        Assert.True(editor.Commit());
        Assert.False(editor.Where.PreviousCommand.CanExecute(null));

        // An arrow counts on from the number; a picked line has none that is known.
        if (!modify)
        {
            editor.OriginalCode!.SelectLineCommand.Execute(LineOf(editor.OriginalCode, "Health++;"));
            Assert.False(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
            Assert.Equal("The earlier hooks cannot be applied, so the picked instruction cannot be counted after them.", editor.OriginalCode!.LineOffer!.Help);
        }
    });

    [Fact]
    public Task Without_code_the_arrows_are_off_and_the_index_can_still_be_typed() => UiThread.RunAsync(async () =>
    {
        var project = new Project("Code", string.Empty, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [Hook("OnHeal", 2)], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "nogame", Token);
        var id = session.Project.Layers[0].Manifests[0].Hooks[0].Id;

        var editor = Editor(session, id, withCode: true);
        await editor.OriginalCode!.LoadCommand.ExecuteAsync(null);

        Assert.True(editor.Where.IsNumbered);
        Assert.False(editor.Where.HasSideChoice);
        Assert.StartsWith("The project has no game folder.", editor.Where.TargetText, StringComparison.Ordinal);
        Assert.Equal("Click the number to type it.", editor.Where.Note);
        Assert.Equal("#2", editor.Where.PositionText);
        Assert.False(editor.Where.PreviousCommand.CanExecute(null));
        Assert.False(editor.Where.NextCommand.CanExecute(null));
        Assert.False(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
        editor.InjectionIndexText = "5";
        Assert.True(editor.Commit());
        Assert.Equal(5, HookOf(session, "OnHeal").InjectionIndex);

        // The same for an editor that was given no code at all.
        var bare = Editor(session, id, withCode: false);
        Assert.Equal("The method's code is not there.", bare.Where.TargetText);
        Assert.False(bare.Where.NextCommand.CanExecute(null));
    });

    [Fact]
    public Task A_line_that_is_gone_gives_way_to_the_nearest_statements_and_comes_back() => UiThread.RunAsync(async () =>
    {
        var (session, editor, stops) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[1].Index));
        var id = editor.Id;

        session.Apply("beyond the end", p => HookEdits.UpdateSimple(p, id, hook => hook with { InjectionIndex = 500 }));

        Assert.True(editor.Where.ShowsLine);
        Assert.Equal("no line", editor.Where.PositionText);
        Assert.Equal(string.Empty, editor.Where.TargetText);
        Assert.Equal(Hinted("The injection index is beyond the end of the method."), editor.Where.Note);
        Assert.Null(editor.Where.Side);
        Assert.False(editor.Where.CanInsertBefore);
        Assert.False(editor.Where.CanInsertAfter);
        Assert.False(editor.Where.NextCommand.CanExecute(null));
        Assert.True(editor.Where.PreviousCommand.CanExecute(null));

        Assert.True(session.Undo());

        Assert.Equal($"line {stops[1].Line}", editor.Where.PositionText);
    });

    [Fact]
    public Task An_index_that_is_wrong_keeps_the_card_by_number() => UiThread.RunAsync(async () =>
    {
        var (session, editor, _) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[1].Index));
        var before = session.Project;

        // The box has to stay, with what is typed and what is wrong with it.
        foreach (var wrong in new[] { "-3", "abc" })
        {
            editor.InjectionIndexText = wrong;

            Assert.True(editor.Where.IsNumbered);
            Assert.False(editor.Where.HasSideChoice);
            Assert.Equal(wrong, editor.InjectionIndexText);
        }

        editor.InjectionIndexText = "2";
        Assert.True(editor.Where.ShowsLine);
        Assert.Same(before, session.Project);
    });

    [Theory]
    [InlineData(IndexBase.Modified)]
    [InlineData(IndexBase.Original)]
    public Task An_untouched_hook_is_written_as_it_was(IndexBase indexBase) => UiThread.RunAsync(async () =>
    {
        var (session, editor, _) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[1].Index + 1, indexBase));
        var before = HookOf(session, "OnHeal");

        Assert.False(editor.HasPendingEdits);
        Assert.False(editor.Commit());
        Assert.False(session.CanUndo);

        // Saving another field writes the position as it was.
        editor.Category = "Player";
        Assert.True(editor.Commit());
        Assert.Equal(before with { Category = "Player" }, HookOf(session, "OnHeal"));
    });

    // ------------------------------------------------------------------------------------------------------------------------ the rows of "In scope here"

    [Fact]
    public Task Adding_a_symbol_appends_it_to_the_argument_string() => UiThread.RunAsync(async () =>
    {
        var project = new Project("Code", string.Empty, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [Hook("OnHeal", 0)], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "scope", Token);
        var editor = Editor(session, session.Project.Layers[0].Manifests[0].Hooks[0].Id, withCode: false);
        var self = new ScopeRow("this", "Game.Player", "this instance", "this", true);
        var amount = new ScopeRow("amount", "int", "parameter a0", "a0", true);
        var unset = new ScopeRow("total", "int", "l0, not set yet", "l0", false);

        // Only with Arguments = Custom.
        Assert.False(editor.AddArgumentCommand.CanExecute(amount));
        editor.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
        Assert.True(editor.AddArgumentCommand.CanExecute(amount));

        editor.AddArgumentCommand.Execute(self);
        Assert.Equal("this", editor.ArgumentString);
        Assert.Equal("this", HookOf(session, "OnHeal").ArgumentString);

        editor.AddArgumentCommand.Execute(amount);
        Assert.Equal("this, a0", HookOf(session, "OnHeal").ArgumentString);

        editor.ArgumentString = "this => a1";
        editor.AddArgumentCommand.Execute(amount);
        Assert.Equal("this, a0 => a1", HookOf(session, "OnHeal").ArgumentString);

        editor.ArgumentString = "=> l0";
        editor.AddArgumentCommand.Execute(amount);
        Assert.Equal("a0 => l0", HookOf(session, "OnHeal").ArgumentString);

        // An unavailable row does nothing.
        Assert.False(editor.AddArgumentCommand.CanExecute(unset));
        editor.AddArgumentCommand.Execute(unset);
        Assert.Equal("a0 => l0", editor.ArgumentString);
    });

    [Fact]
    public Task The_argument_help_names_what_is_passed_and_says_what_is_wrong() => UiThread.RunAsync(async () =>
    {
        var (_, editor, _) = await OpenAsync("OnHeal", (_, s) => Hook("OnHeal", s[1].Index));
        Assert.False(editor.ShowsArgumentString);

        editor.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
        Assert.True(editor.ShowsArgumentString);
        Assert.Equal("Passes nothing. Click a row of In scope here to add it.", editor.ArgumentHelp);
        editor.ArgumentString = "this, p0, a0.Length, true";
        Assert.Equal("Passes this, amount, amount.Length, true. Click a row of In scope here to add it.", editor.ArgumentHelp);
        Assert.False(editor.ArgumentHelpIsError);

        editor.ArgumentString = "banana";
        Assert.True(editor.ArgumentHelpIsError);
        Assert.StartsWith("'banana' is not an argument.", editor.ArgumentHelp, StringComparison.Ordinal);

        // Without Custom the arguments of the string are not passed; the box is there for the return value, or for text it already has.
        editor.ArgumentString = null;
        editor.ArgumentBehavior = ArgumentBehavior.All;
        Assert.False(editor.ShowsArgumentString);
        editor.ReturnBehavior = ReturnBehavior.UseArgumentString;
        Assert.True(editor.ShowsArgumentString);
        Assert.Equal("Only the part after => is used unless Arguments is Custom.", editor.ArgumentHelp);
    });

    [Fact]
    public Task The_return_choices_are_worded_for_the_method_and_offer_the_retired_one_only_to_a_hook_that_has_it() => UiThread.RunAsync(async () =>
    {
        var project = new Project("Code", string.Empty, null,
        [
            new Layer("base", LayerRole.Base, false, "build-1",
            [
                new Manifest(
                    CorpusGame.AssemblyFile,
                    [
                        Hook("OnHeal", 0),
                        Hook("OnOld", 0),
                        Hook("OnBool", 0) with { Signature = new MethodSignature(MethodExposure.Public, "System.Boolean", "CanHeal", []) },
                    ],
                    [],
                    []),
            ]),
        ]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "returns", Token);
        HookId Id(string name) => HookOf(session, name).Id;

        var plain = Editor(session, Id("OnHeal"), withCode: false);
        Assert.Equal(
            [
                new ReturnChoice(ReturnBehavior.Continue, "Always continue"),
                new ReturnChoice(ReturnBehavior.ExitWhenNonNull, "Return when a plugin returns non-null"),
                new ReturnChoice(ReturnBehavior.ExitWhenValidType, "Return its value when it has the type of the method"),
                new ReturnChoice(ReturnBehavior.UseArgumentString, "Use the argument string"),
            ],
            plain.ReturnChoices);

        // A project file leaves a retired hook out when it is read, so the value is put on a hook of the open project.
        session.Apply("retired", p => HookEdits.UpdateSimple(p, Id("OnOld"), hook => hook with { ReturnBehavior = ReturnBehavior.ModifyRefArg }));
        var old = Editor(session, Id("OnOld"), withCode: false);
        Assert.Equal(new ReturnChoice(ReturnBehavior.ModifyRefArg, "Modify ref arg (retired)"), old.ReturnChoices[^1]);
        Assert.Equal(5, old.ReturnChoices.Count);

        // Once it is changed and applied the hook no longer has it.
        old.ReturnBehavior = ReturnBehavior.Continue;
        Assert.Equal(5, old.ReturnChoices.Count);
        Assert.True(old.Commit());
        Assert.Equal(4, old.ReturnChoices.Count);

        var boolean = Editor(session, Id("OnBool"), withCode: false);
        Assert.Equal("Return its value when it is a bool", boolean.ReturnChoices.Single(static choice => choice.Value == ReturnBehavior.ExitWhenValidType).Label);

        Assert.Equal(
            ["None", "This", "Parameters", "This + parameters", "Custom"],
            SimpleHookEditorViewModel.ArgumentChoices.Select(static choice => choice.Label));
        Assert.Equal(Enum.GetValues<ArgumentBehavior>(), SimpleHookEditorViewModel.ArgumentChoices.Select(static choice => choice.Value));
    });
}
