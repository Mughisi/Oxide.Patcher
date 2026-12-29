using System.ComponentModel;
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

public sealed class MethodCodeViewModelTests : IDisposable
{
    private const string _behindReason = "The index counts instructions that earlier hooks added, so it has no place in the original code.";

    private const string _source = """
        namespace Game
        {
            public abstract class Player
            {
                public int Health;

                public void Update() { Health++; }

                public int Heal(int amount)
                {
                    Health += amount;
                    return Health;
                }

                public abstract void Die();

                public void Sum(int[] items)
                {
                    foreach (int item in items)
                    {
                        Health += item;
                    }
                }

                public void Count(int times)
                {
                    for (int i = 0; i < times; i++)
                    {
                        Health += i;
                    }
                }

                public System.Collections.Generic.IEnumerable<int> Counts()
                {
                    yield return Health;
                }
            }
        }
        """;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    private static readonly MethodSignature _die = new(MethodExposure.Public, "System.Void", "Die", []);

    private static readonly MethodSignature _sum = new(MethodExposure.Public, "System.Void", "Sum", ["System.Int32[]"]);

    private static readonly MethodSignature _count = new(MethodExposure.Public, "System.Void", "Count", ["System.Int32"]);

    private static readonly MethodSignature _counts = new(MethodExposure.Public, "System.Collections.Generic.IEnumerable`1<System.Int32>", "Counts", []);

    private readonly TempDirectory _temp = new();
    private readonly GameCodeService _real = new();
    private readonly GameAssemblyService _assemblies = new();
    private readonly FakeGameCodeService _code = new();
    private readonly List<IDisposable> _disposables = [];

    public MethodCodeViewModelTests() => _code.OnDecompileAsync = _real.DecompileAsync;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MethodKey Heal => new(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal);

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        _real.Dispose();
        _assemblies.Dispose();
        _temp.Dispose();
    }

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    private string WriteGame(string name = "game", string? source = null)
    {
        var folder = _temp.Combine(name);
        CorpusGame.Write(folder);
        File.WriteAllBytes(Path.Combine(folder, CorpusGame.AssemblyFile), CorpusCompiler.Compile(source ?? _source, "Game", FakeOxideCore.Build()));

        return folder;
    }

    private static SimpleHook Hook(string name, int index, MethodSignature? signature = null, IndexBase indexBase = IndexBase.Original, int order = 0, string? hookName = null) =>
        CorpusGame.Simple(name, signature ?? CorpusGame.Heal, index) with { IndexBase = indexBase, Order = order, HookName = hookName ?? name };

    private async Task<ProjectSession> OpenAsync(string gameFolder, params HookDefinition[] hooks)
    {
        var project = new Project("Code", gameFolder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [.. hooks], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "project", Token);
        if (session.Project.TargetDirectory != gameFolder)
        {
            session.Apply("game folder", p => p with { TargetDirectory = gameFolder });
        }

        return session;
    }

    private MethodCodeViewModel ForHook(ProjectSession session, HookDefinition hook, IGameCodeService? code = null)
    {
        var viewModel = MethodCodeViewModel.ForHook(hook.Id, session, code ?? _code, _assemblies);
        _disposables.Add(viewModel);

        return viewModel;
    }

    private MethodCodeViewModel ForMethod(ProjectSession session, MethodKey key, IGameAssemblyService? assemblies = null)
    {
        var viewModel = MethodCodeViewModel.ForMethod(key, session, _code, assemblies ?? _assemblies);
        _disposables.Add(viewModel);

        return viewModel;
    }

    private async Task<DecompiledMethod> CodeOfAsync(string folder, MethodSignature? signature = null)
    {
        var result = await _real.DecompileAsync(folder, Heal with { Signature = signature ?? CorpusGame.Heal }, Token);
        Assert.Equal(DecompileOutcome.Ok, result.Outcome);

        return result.Method!;
    }

    private static int LineOf(DecompiledMethod code, string text)
    {
        var lines = code.Text.Split('\n');
        var line = Array.FindIndex(lines, l => l.Contains(text, StringComparison.Ordinal));
        Assert.True(line >= 0, $"'{text}' is not in:\n{code.Text}");

        return line + 1;
    }

    private static int EntryOf(DecompiledMethod code, string text) => code.StatementAtLine(LineOf(code, text))!.EntryInstruction!.Value;

    private static void SetIndex(ProjectSession session, HookId id, int index, IndexBase? indexBase = null) =>
        session.Apply("index", project => HookEdits.UpdateSimple(project, id, hook => hook with { InjectionIndex = index, IndexBase = indexBase ?? hook.IndexBase }));

    private static async Task WaitForAsync(MethodCodeViewModel viewModel, Func<bool> condition)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, PropertyChangedEventArgs e)
        {
            if (condition())
            {
                done.TrySetResult();
            }
        }

        viewModel.PropertyChanged += Check;
        viewModel.Il.PropertyChanged += Check;
        try
        {
            if (!condition())
            {
                await done.Task.WaitAsync(_timeout, Token);
            }
        }
        finally
        {
            viewModel.PropertyChanged -= Check;
            viewModel.Il.PropertyChanged -= Check;
        }
    }

    private static bool BothReady(MethodCodeViewModel viewModel) => viewModel.State == CodeViewState.Ready && viewModel.Il.State == MethodListingState.Ready;

    /// <summary>
    /// A decompile the test completes by hand: the token the view-model passed, and the answer.
    /// </summary>
    private sealed class PendingDecompile(string folder, CancellationToken token)
    {
        public string Folder { get; } = folder;

        public CancellationToken Token { get; } = token;

        public TaskCompletionSource<DecompileResult> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Makes every decompile wait until the test answers it. The service ignores cancellation on purpose: the view-model must not rely on it.
    /// </summary>
    private List<PendingDecompile> HoldDecompiles()
    {
        var pending = new List<PendingDecompile>();
        _code.OnDecompileAsync = (folder, _, ct) =>
        {
            var decompile = new PendingDecompile(folder, ct);
            pending.Add(decompile);

            return new ValueTask<DecompileResult>(decompile.Answer.Task);
        };

        return pending;
    }

    private static DecompileResult Answer(string text) => new(DecompileOutcome.Ok, null, new DecompiledMethod(text));

    [Fact]
    public Task What_is_in_scope_follows_the_code_the_IL_and_the_position_of_the_hook() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder, _count);
        var hook = Hook("OnCount", EntryOf(code, "Health +="), _count);
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(["this", "a0", "l0"], viewModel.Scope.Rows.Take(3).Select(row => row.Token));
        var counter = viewModel.Scope.Rows[2];
        Assert.Equal(("i", true), (counter.Name, counter.IsAvailable));
        Assert.Equal($"local l0, set at line {LineOf(code, "for (")}", counter.Note);

        // Only the position moves: in front of the loop the counter is not there yet.
        SetIndex(session, hook.Id, 0);

        Assert.False(viewModel.Scope.Rows[2].IsAvailable);
        Assert.StartsWith("l0, ", viewModel.Scope.Rows[2].Note, StringComparison.Ordinal);
    });

    [Fact]
    public Task What_is_in_scope_says_why_a_method_without_code_lists_nothing() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var hook = Hook("OnDie", 0, _die);
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Empty(viewModel.Scope.Rows);
        Assert.Equal(viewModel.Il.Message, viewModel.Scope.Message);
        Assert.Contains("no IL", viewModel.Scope.Message, StringComparison.Ordinal);

        session.Apply("game folder", project => project with { TargetDirectory = _temp.Combine("nowhere") });
        await WaitForAsync(viewModel, () => viewModel.Il.State == MethodListingState.GameFolderNotSet);

        Assert.Empty(viewModel.Scope.Rows);
        Assert.Equal(viewModel.Il.Message, viewModel.Scope.Message);
    });

    // ------------------------------------------------------------------------------------------------------------------------ loading

    [Fact]
    public Task Loads_the_code_and_the_IL_of_the_hook_method() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder);
        var hook = Hook("OnHeal", EntryOf(code, "return Health;"));
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);
        Assert.Equal(CodeViewState.Loading, viewModel.State);
        Assert.Equal(CodePaneMode.Both, viewModel.Mode);
        Assert.Empty(_code.Decompilations);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(CodeViewState.Ready, viewModel.State);
        Assert.Null(viewModel.Message);
        Assert.Equal(Heal, viewModel.Key);
        Assert.Equal(code.Text, viewModel.Text);
        Assert.Equal(code.LineCount, viewModel.LineCount);
        Assert.Equal((folder, Heal), Assert.Single(_code.Decompilations));
        Assert.Equal(MethodListingState.Ready, viewModel.Il.State);
        Assert.Equal(code.InstructionCount, viewModel.Il.Rows.Length);
        Assert.Equal(LineOf(code, "return Health;"), viewModel.InjectionLine);
        Assert.Null(viewModel.InjectionNote);
        Assert.Empty(viewModel.Markers);
        Assert.Null(viewModel.MarkersNote);
        Assert.Equal(0, viewModel.SelectedLine);
        Assert.Null(viewModel.HighlightedIlIndexes);
    });

    [Fact]
    public Task The_injection_line_follows_the_index_without_decompiling_again() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder);
        var hook = Hook("OnHeal", EntryOf(code, "return Health;"));
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);
        await viewModel.LoadCommand.ExecuteAsync(null);
        var add = LineOf(code, "Health += amount;");

        SetIndex(session, hook.Id, EntryOf(code, "Health += amount;"));

        Assert.Equal(add, viewModel.InjectionLine);
        Assert.Null(viewModel.InjectionNote);

        // A position inside the statement is drawn on it, with the reason.
        SetIndex(session, hook.Id, EntryOf(code, "Health += amount;") + 1);

        Assert.Equal(add, viewModel.InjectionLine);
        Assert.Equal("The hook runs in the middle of this statement.", viewModel.InjectionNote);

        SetIndex(session, hook.Id, 500);

        Assert.Null(viewModel.InjectionLine);
        Assert.Equal("The injection index is beyond the end of the method.", viewModel.InjectionNote);

        SetIndex(session, hook.Id, EntryOf(code, "return Health;"), IndexBase.Modified);

        Assert.Equal(LineOf(code, "return Health;"), viewModel.InjectionLine);
        Assert.Null(viewModel.InjectionNote);
        Assert.Single(_code.Decompilations);
        Assert.Equal(CodeViewState.Ready, viewModel.State);
    });

    [Fact]
    public Task A_Modified_index_behind_a_hook_that_changes_the_body_gives_no_line_and_the_exact_reason_in_InjectionNote() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder);
        var earlier = Hook("Earlier", 0);
        var hook = Hook("OnHeal", EntryOf(code, "return Health;"), indexBase: IndexBase.Modified, order: 1);
        var session = await OpenAsync(folder, earlier, hook);
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(CodeViewState.Ready, viewModel.State);
        Assert.Null(viewModel.InjectionLine);
        Assert.Equal(_behindReason, viewModel.InjectionNote);
        Assert.Null(viewModel.Il.InjectionIndex);
        Assert.Equal(_behindReason, viewModel.Il.Message);

        // The hook in front goes: both panes mark the hook.
        session.Apply("disable", project => HookEdits.UpdateSimple(project, earlier.Id, h => h with { Disabled = true }));

        Assert.Equal(LineOf(code, "return Health;"), viewModel.InjectionLine);
        Assert.Null(viewModel.InjectionNote);
        Assert.Equal(EntryOf(code, "return Health;"), viewModel.Il.InjectionIndex);
        Assert.Single(_code.Decompilations);
    });

    [Fact]
    public Task A_Modified_index_of_the_first_hook_on_the_method_is_placed() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder);
        var hook = Hook("OnHeal", EntryOf(code, "return Health;"), indexBase: IndexBase.Modified);
        var session = await OpenAsync(folder, hook, Hook("Later", 0, order: 1));
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(LineOf(code, "return Health;"), viewModel.InjectionLine);
        Assert.Equal(EntryOf(code, "return Health;"), viewModel.Il.InjectionIndex);
        Assert.Null(viewModel.InjectionNote);
    });

    // ------------------------------------------------------------------------------------------------------------------------ markers

    [Fact]
    public Task Two_other_hooks_on_the_method_become_markers_and_the_hook_itself_is_not_a_marker_but_the_injection_line() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder);
        var hook = Hook("OnHeal", EntryOf(code, "return Health;"), order: 2);
        var first = Hook("First", EntryOf(code, "Health += amount;"), hookName: "OnSame");
        var second = Hook("Second", EntryOf(code, "return Health;"), order: 1, hookName: "OnSame");
        var elsewhere = Hook("Elsewhere", 0, CorpusGame.Update);
        var session = await OpenAsync(folder, hook, first, second, elsewhere);
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(LineOf(code, "return Health;"), viewModel.InjectionLine);
        Assert.Equal(
            [(first.Id, "OnSame", LineOf(code, "Health += amount;")), (second.Id, "OnSame", LineOf(code, "return Health;"))],
            viewModel.Markers.Select(static marker => (marker.HookId, marker.HookName, marker.Line)));
        Assert.Null(viewModel.MarkersNote);

        session.Apply("remove", EditorCorpus.Remove(first.Id));

        Assert.Equal(second.Id, Assert.Single(viewModel.Markers).HookId);
        Assert.Single(_code.Decompilations);
    });

    [Fact]
    public Task A_hook_that_cannot_be_drawn_is_named_with_its_reason_in_MarkersNote() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var hook = Hook("OnHeal", 0);
        var behind = Hook("Behind", 1, indexBase: IndexBase.Modified, order: 1);
        var beyond = Hook("Beyond", 500, order: 2);
        var session = await OpenAsync(folder, hook, behind, beyond);
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Empty(viewModel.Markers);
        Assert.Equal($"Behind is not marked: {_behindReason}\nBeyond is not marked: The injection index is beyond the end of the method.", viewModel.MarkersNote);
    });

    [Fact]
    public Task Disabled_hooks_come_after_the_hooks_the_engine_applies() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder);
        var off = Hook("Off", EntryOf(code, "Health += amount;")) with { Disabled = true };
        var offModified = Hook("OffModified", 0, indexBase: IndexBase.Modified) with { Disabled = true };
        var hook = Hook("OnHeal", EntryOf(code, "return Health;"), indexBase: IndexBase.Modified, order: 1);
        var session = await OpenAsync(folder, off, offModified, hook);
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        // The disabled hooks do not stand in front of the hook, and the enabled hook stands in front of them.
        Assert.Equal(LineOf(code, "return Health;"), viewModel.InjectionLine);
        Assert.Equal(off.Id, Assert.Single(viewModel.Markers).HookId);
        Assert.Equal($"OffModified is not marked: {_behindReason}", viewModel.MarkersNote);
    });

    // ------------------------------------------------------------------------------------------------------------------------ selection

    [Fact]
    public Task Selecting_a_line_highlights_the_IL_rows_of_its_statement_and_selecting_a_row_selects_the_line() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder);
        var session = await OpenAsync(folder);
        var viewModel = ForMethod(session, Heal);
        await viewModel.LoadCommand.ExecuteAsync(null);
        var scrolled = new List<int>();
        viewModel.Il.ScrollToIndex += (_, index) => scrolled.Add(index);
        var add = LineOf(code, "Health += amount;");
        var addStatement = code.StatementAtLine(add)!;
        var back = LineOf(code, "return Health;");
        var backStatement = code.StatementAtLine(back)!;

        viewModel.SelectLineCommand.Execute(add);

        Assert.Equal(add, viewModel.SelectedLine);
        Assert.Equal((addStatement.InstructionStart, addStatement.InstructionEnd - 1), viewModel.HighlightedIlIndexes);
        Assert.Equal((addStatement.StartLine, addStatement.EndLine), viewModel.HighlightedLines);
        Assert.Equal([addStatement.InstructionStart], scrolled);

        viewModel.SelectIlRowCommand.Execute(viewModel.Il.Rows[backStatement.InstructionEnd - 1]);

        Assert.Equal(back, viewModel.SelectedLine);
        Assert.Equal((backStatement.InstructionStart, backStatement.InstructionEnd - 1), viewModel.HighlightedIlIndexes);
        Assert.Equal((backStatement.StartLine, backStatement.EndLine), viewModel.HighlightedLines);
        Assert.Single(scrolled);

        // A line without a statement is selected and highlights nothing; a line the text does not have selects nothing.
        viewModel.SelectLineCommand.Execute(LineOf(code, "{"));

        Assert.Equal(LineOf(code, "{"), viewModel.SelectedLine);
        Assert.Null(viewModel.HighlightedIlIndexes);
        Assert.Null(viewModel.HighlightedLines);

        viewModel.SelectLineCommand.Execute(code.LineCount + 1);

        Assert.Equal(0, viewModel.SelectedLine);
        Assert.Null(viewModel.HighlightedIlIndexes);
    });

    [Fact]
    public Task A_row_that_no_statement_covers_or_that_is_of_an_old_listing_selects_no_line() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var session = await OpenAsync(folder);
        var viewModel = ForMethod(session, Heal with { Signature = _counts });
        await viewModel.LoadCommand.ExecuteAsync(null);
        var row = viewModel.Il.Rows[0];

        viewModel.SelectIlRowCommand.Execute(row);

        Assert.Equal(0, viewModel.SelectedLine);
        Assert.Null(viewModel.HighlightedIlIndexes);
        Assert.False(viewModel.HookHereCommand.CanExecute(null));
        Assert.NotNull(viewModel.HookHereNote);

        await viewModel.ReloadCommand.ExecuteAsync(null);
        Assert.Null(viewModel.HookHereNote);

        viewModel.SelectIlRowCommand.Execute(row);
        viewModel.SelectIlRowCommand.Execute(null);

        Assert.Null(viewModel.HookHereNote);
    });

    // ------------------------------------------------------------------------------------------------------------------------ hook here

    [Fact]
    public Task HookHere_raises_the_request_with_the_instruction_index_of_the_selected_statement_and_null_without_a_selection() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder);
        var session = await OpenAsync(folder);
        var viewModel = ForMethod(session, Heal);
        var requests = new List<(MethodKey, int?)>();
        viewModel.HookRequested += (_, e) => requests.Add((e.Method, e.Row));
        var changes = 0;
        viewModel.HookHereCommand.CanExecuteChanged += (_, _) => changes++;
        Assert.False(viewModel.HookHereCommand.CanExecute(null));

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.True(viewModel.HookHereCommand.CanExecute(null));
        Assert.True(changes > 0);
        viewModel.HookHereCommand.Execute(null);
        viewModel.SelectLineCommand.Execute(LineOf(code, "return Health;"));
        viewModel.HookHereCommand.Execute(null);

        Assert.Equal([(Heal, null), (Heal, EntryOf(code, "return Health;"))], requests);
        Assert.Null(viewModel.HookHereNote);
    });

    [Fact]
    public Task HookHere_is_refused_with_the_reason_on_a_line_that_has_no_entry() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder, _sum);
        var header = LineOf(code, "foreach");
        var statement = code.StatementAtLine(header)!;
        Assert.Null(statement.EntryInstruction);
        var session = await OpenAsync(folder);
        var viewModel = ForMethod(session, Heal with { Signature = _sum });
        var requests = 0;
        viewModel.HookRequested += (_, _) => requests++;
        await viewModel.LoadCommand.ExecuteAsync(null);

        viewModel.SelectLineCommand.Execute(header);

        Assert.Equal(statement.NoEntryReason, viewModel.HookHereNote);
        Assert.False(viewModel.HookHereCommand.CanExecute(null));

        viewModel.SelectLineCommand.Execute(LineOf(code, "{"));

        Assert.Equal("A brace, not a statement", viewModel.HookHereNote);
        Assert.False(viewModel.HookHereCommand.CanExecute(null));
        viewModel.HookHereCommand.Execute(null);
        Assert.Equal(0, requests);
    });

    [Fact]
    public Task HookHere_of_a_selected_instruction_uses_the_part_of_the_loop_header_it_belongs_to() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder, _count);
        var header = LineOf(code, "for (");

        // The parts share the line. In the IL: the initializer first, then (after the body) the iterator and the condition.
        var parts = code.Statements.Where(s => s.StartLine == header).ToList();
        Assert.Equal(3, parts.Count);
        Assert.All(parts, part => Assert.NotNull(part.EntryInstruction));
        var session = await OpenAsync(folder);
        var viewModel = ForMethod(session, Heal with { Signature = _count });
        var requests = new List<int?>();
        viewModel.HookRequested += (_, e) => requests.Add(e.Row);
        await viewModel.LoadCommand.ExecuteAsync(null);

        foreach (var part in parts)
        {
            viewModel.SelectIlRowCommand.Execute(viewModel.Il.Rows[part.EntryInstruction!.Value]);
            Assert.Equal(header, viewModel.SelectedLine);
            Assert.Equal((part.InstructionStart, part.InstructionEnd - 1), viewModel.HighlightedIlIndexes);
            Assert.Null(viewModel.HookHereNote);
            viewModel.HookHereCommand.Execute(null);
        }

        // Selecting the line itself still means the part that runs first.
        viewModel.SelectLineCommand.Execute(header);
        viewModel.HookHereCommand.Execute(null);

        Assert.Equal([.. parts.Select(part => part.EntryInstruction), parts[0].EntryInstruction], requests);
        Assert.Equal(3, requests.Distinct().Count());
    });

    [Fact]
    public Task HookHere_stays_refused_for_the_return_on_the_closing_brace() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder, CorpusGame.Update);
        var session = await OpenAsync(folder);
        var viewModel = ForMethod(session, Heal with { Signature = CorpusGame.Update });
        await viewModel.LoadCommand.ExecuteAsync(null);
        var last = viewModel.Il.Rows[^1];
        Assert.Equal("ret", last.OpCode);
        var statement = code.Statements.Single(s => s.InstructionStart <= last.Index && last.Index < s.InstructionEnd);
        Assert.Equal("}", code.Text.Split('\n')[statement.StartLine - 1].Trim());

        viewModel.SelectIlRowCommand.Execute(last);

        Assert.Equal(statement.StartLine, viewModel.SelectedLine);
        Assert.Equal("A brace, not a statement", viewModel.HookHereNote);
        Assert.False(viewModel.HookHereCommand.CanExecute(null));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task HookHere_on_a_selected_line_is_refused_while_the_instructions_are_missing(bool arrive) => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder);
        var method = await _assemblies.FindMethodAsync(folder, Hook("OnHeal", 0), Token);
        var answer = new TaskCompletionSource<Mono.Cecil.MethodDefinition?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var assemblies = new FakeGameAssemblyService { OnFindAsync = (_, _, _) => new ValueTask<Mono.Cecil.MethodDefinition?>(answer.Task) };
        var session = await OpenAsync(folder);
        var viewModel = ForMethod(session, Heal, assemblies);
        var requests = new List<int?>();
        viewModel.HookRequested += (_, e) => requests.Add(e.Row);
        var load = viewModel.LoadCommand.ExecuteAsync(null);
        await WaitForAsync(viewModel, () => viewModel.State == CodeViewState.Ready);

        viewModel.SelectLineCommand.Execute(LineOf(code, "return Health;"));
        viewModel.HookHereCommand.Execute(null);

        Assert.False(viewModel.HookHereCommand.CanExecute(null));
        Assert.Empty(requests);
        Assert.Equal("The instructions of the method are not loaded, so there is no position for a hook here.", viewModel.HookHereNote);

        answer.SetResult(arrive ? method : null);
        await load.WaitAsync(_timeout, Token);
        viewModel.HookHereCommand.Execute(null);

        if (arrive)
        {
            Assert.Null(viewModel.HookHereNote);
            Assert.Equal([EntryOf(code, "return Health;")], requests);
        }
        else
        {
            Assert.Equal(MethodListingState.MethodNotFound, viewModel.Il.State);
            Assert.NotNull(viewModel.HookHereNote);
            Assert.False(viewModel.HookHereCommand.CanExecute(null));
            Assert.Empty(requests);
        }
    });

    // ------------------------------------------------------------------------------------------------------------------------ the header of a method's tab

    [Fact]
    public Task The_button_names_the_selected_line_and_hooks_there() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder);
        var session = await OpenAsync(folder);
        var viewModel = ForMethod(session, Heal);
        var requests = new List<int?>();
        viewModel.HookRequested += (_, e) => requests.Add(e.Row);
        var texts = new List<string>();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MethodCodeViewModel.HookButtonText))
            {
                texts.Add(viewModel.HookButtonText);
            }
        };
        Assert.Equal("Add hook at the start", viewModel.HookButtonText);
        await viewModel.LoadCommand.ExecuteAsync(null);
        var line = LineOf(code, "return Health;");

        viewModel.SelectLineCommand.Execute(line);

        Assert.Equal($"Add hook before line {line}", viewModel.HookButtonText);
        Assert.Equal(viewModel.HookButtonText, texts[^1]);
        viewModel.HookHereCommand.Execute(null);
        Assert.Equal([EntryOf(code, "return Health;")], requests);

        // A line that takes no hook is not named, and the button is off.
        viewModel.SelectLineCommand.Execute(1);

        Assert.Equal("Add hook at the start", viewModel.HookButtonText);
        Assert.Equal("Add hook at the start", texts[^1]);
        Assert.False(viewModel.HookHereCommand.CanExecute(null));
    });

    [Fact]
    public Task Without_a_selected_line_the_button_hooks_at_the_start_even_when_the_instructions_cannot_be_read() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var assemblies = new FakeGameAssemblyService { OnFindAsync = (_, _, _) => new ValueTask<Mono.Cecil.MethodDefinition?>((Mono.Cecil.MethodDefinition?)null) };
        var session = await OpenAsync(folder);
        var viewModel = ForMethod(session, Heal, assemblies);
        var requests = new List<int?>();
        viewModel.HookRequested += (_, e) => requests.Add(e.Row);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Empty(viewModel.Il.Rows);
        Assert.True(viewModel.HookHereCommand.CanExecute(null));
        viewModel.HookHereCommand.Execute(null);
        Assert.Equal([null], requests);
    });

    [Fact]
    public Task The_header_texts_say_where_the_method_is_its_signature_and_what_is_known_of_its_declaration() => UiThread.RunAsync(async () =>
    {
        var session = await OpenAsync(WriteGame());
        var viewModel = ForMethod(session, Heal);
        Assert.Equal((string.Empty, string.Empty, string.Empty), (viewModel.PathText, viewModel.SignatureText, viewModel.DeclarationText));
        var changed = new HashSet<string?>();
        viewModel.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal($"{CorpusGame.AssemblyFile} \u203a {CorpusGame.TypeName}", viewModel.PathText);
        Assert.Equal("Heal(Int32)", viewModel.SignatureText);
        Assert.Equal("public int", viewModel.DeclarationText);
        Assert.Contains(nameof(MethodCodeViewModel.PathText), changed);
        Assert.Contains(nameof(MethodCodeViewModel.SignatureText), changed);
        Assert.Contains(nameof(MethodCodeViewModel.DeclarationText), changed);
    });

    // ------------------------------------------------------------------------------------------------------------------------ states

    [Theory]
    [InlineData("")]
    [InlineData("nowhere")]
    public Task GameFolderNotSet(string folderName) => UiThread.RunAsync(async () =>
    {
        var folder = folderName.Length == 0 ? folderName : _temp.Combine(folderName);
        var hook = Hook("OnHeal", 0);
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(CodeViewState.GameFolderNotSet, viewModel.State);
        Assert.Contains("see the code", viewModel.Message, StringComparison.Ordinal);
        Assert.Equal(MethodListingState.GameFolderNotSet, viewModel.Il.State);
        Assert.Empty(viewModel.Text);
        Assert.Equal(0, viewModel.LineCount);
        Assert.Empty(_code.Decompilations);
        Assert.False(viewModel.HookHereCommand.CanExecute(null));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MethodNotFound(bool noAssembly) => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var hook = noAssembly
            ? Hook("OnHeal", 0) with { AssemblyName = "Missing.dll" }
            : Hook("OnHeal", 0, CorpusGame.Heal with { Name = "Missing" });
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(CodeViewState.MethodNotFound, viewModel.State);
        Assert.Contains("Missing", viewModel.Message, StringComparison.Ordinal);
        Assert.Empty(viewModel.Text);
        Assert.Null(viewModel.InjectionLine);
    });

    [Fact]
    public Task NoBody() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var hook = Hook("OnDie", 0, _die);
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(CodeViewState.NoBody, viewModel.State);
        Assert.Contains("abstract", viewModel.Message, StringComparison.Ordinal);
        Assert.Empty(viewModel.Text);
        Assert.Empty(viewModel.Il.Rows);
        Assert.Null(viewModel.InjectionLine);
        Assert.Null(viewModel.InjectionNote);
        Assert.False(viewModel.HookHereCommand.CanExecute(null));
        foreach (var mode in Enum.GetValues<CodePaneMode>())
        {
            viewModel.Mode = mode;
            Assert.Equal(mode, viewModel.Mode);
        }

        Assert.Single(_code.Decompilations);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Failed_keeps_the_IL(bool throws) => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        _code.OnDecompileAsync = (_, _, _) => throws
            ? throw new ObjectDisposedException("GameCodeService")
            : ValueTask.FromResult(new DecompileResult(DecompileOutcome.Failed, "The decompiler failed.", null));
        var hook = Hook("OnHeal", 2);
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(CodeViewState.Failed, viewModel.State);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.Message));
        Assert.Empty(viewModel.Text);
        Assert.Equal(MethodListingState.Ready, viewModel.Il.State);
        Assert.NotEmpty(viewModel.Il.Rows);
        Assert.Equal(2, viewModel.Il.InjectionIndex);
        Assert.Null(viewModel.InjectionLine);
        Assert.False(viewModel.HookHereCommand.CanExecute(null));

        // A new hook at the start of the method needs neither.
        var method = ForMethod(session, Heal);
        await method.LoadCommand.ExecuteAsync(null);
        Assert.Equal(CodeViewState.Failed, method.State);
        Assert.True(method.HookHereCommand.CanExecute(null));
    });

    [Fact]
    public Task A_method_whose_code_is_compiled_elsewhere_is_ready_and_says_why_nothing_maps() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder, _counts);
        Assert.NotNull(code.NoMapReason);
        var hook = Hook("OnCounts", 0, _counts);
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(CodeViewState.Ready, viewModel.State);
        Assert.Equal(code.NoMapReason, viewModel.Message);
        Assert.Null(viewModel.InjectionLine);
        Assert.Equal(code.NoMapReason, viewModel.InjectionNote);
    });

    // ------------------------------------------------------------------------------------------------------------------------ reloading

    [Fact]
    public Task Changing_the_game_folder_reloads_and_a_stale_result_is_never_shown() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var other = WriteGame("other");
        var pending = HoldDecompiles();
        var hook = Hook("OnHeal", 0);
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);
        var first = viewModel.LoadCommand.ExecuteAsync(null);
        var shown = new List<string>();
        viewModel.PropertyChanged += (_, e) => shown.Add(viewModel.Text);

        session.Apply("folder", project => project with { TargetDirectory = other });

        Assert.Equal(2, pending.Count);
        Assert.Equal(other, pending[1].Folder);
        Assert.True(pending[0].Token.IsCancellationRequested);
        Assert.False(pending[1].Token.IsCancellationRequested);

        pending[0].Answer.SetResult(Answer("stale"));
        await first.WaitAsync(_timeout, Token);
        Assert.Equal(CodeViewState.Loading, viewModel.State);
        Assert.Empty(viewModel.Text);

        pending[1].Answer.SetResult(Answer("fresh"));
        await WaitForAsync(viewModel, () => viewModel.State == CodeViewState.Ready);
        Assert.Equal("fresh", viewModel.Text);
        Assert.DoesNotContain("stale", shown);
    });

    [Fact]
    public Task A_second_load_supersedes_the_first_even_when_the_first_answers_last() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var pending = HoldDecompiles();
        var session = await OpenAsync(folder);
        var viewModel = ForMethod(session, Heal);

        var first = viewModel.LoadCommand.ExecuteAsync(null);
        var second = viewModel.ReloadCommand.ExecuteAsync(null);

        pending[1].Answer.SetResult(Answer("second"));
        await second.WaitAsync(_timeout, Token);
        pending[0].Answer.SetResult(Answer("first"));
        await first.WaitAsync(_timeout, Token);

        Assert.Equal("second", viewModel.Text);
        Assert.Equal(CodeViewState.Ready, viewModel.State);
        Assert.Empty(_code.Invalidations);
    });

    [Fact]
    public Task Game_files_that_were_invalidated_are_read_again() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var hook = Hook("OnHeal", 0);
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook, _real);
        await viewModel.LoadCommand.ExecuteAsync(null);
        viewModel.SelectLineCommand.Execute(1);
        var instructions = viewModel.Il.Rows.Length;

        // A game update: the files change, then whoever wrote or found them tells the services (as a patch write does).
        WriteGame(source: _source.Replace("Health += amount;", "Health += amount; Health += 7;", StringComparison.Ordinal));
        _assemblies.Invalidate(folder);
        _real.Invalidate(folder + Path.DirectorySeparatorChar);
        await WaitForAsync(viewModel, () => BothReady(viewModel) && viewModel.Il.Rows.Length > instructions);
        await WaitForAsync(viewModel, () => viewModel.Text.Contains("Health += 7;", StringComparison.Ordinal));

        Assert.Equal(0, viewModel.SelectedLine);
        Assert.Null(viewModel.HighlightedIlIndexes);
        Assert.NotNull(viewModel.InjectionLine);
    });

    [Fact]
    public Task Invalidation_of_another_folder_is_ignored_and_a_load_in_flight_is_superseded_by_one_of_the_same_folder() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var pending = HoldDecompiles();
        var session = await OpenAsync(folder);
        var viewModel = ForMethod(session, Heal);
        _code.Invalidate(folder);
        Assert.Empty(pending);

        var first = viewModel.LoadCommand.ExecuteAsync(null);
        _code.Invalidate(_temp.Combine("elsewhere"));
        Assert.Single(pending);
        Assert.False(pending[0].Token.IsCancellationRequested);

        _code.Invalidate((OperatingSystem.IsWindows() ? folder.ToUpperInvariant() : folder) + Path.DirectorySeparatorChar);

        Assert.Equal(2, pending.Count);
        Assert.True(pending[0].Token.IsCancellationRequested);
        pending[0].Answer.SetResult(Answer("old files"));
        await first.WaitAsync(_timeout, Token);
        Assert.Equal(CodeViewState.Loading, viewModel.State);
        pending[^1].Answer.SetResult(Answer("new files"));
        await WaitForAsync(viewModel, () => viewModel.State == CodeViewState.Ready);
        Assert.Equal("new files", viewModel.Text);
    });

    [Fact]
    public Task The_reload_button_of_the_IL_viewer_reloads_the_code_too() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var session = await OpenAsync(folder);
        var viewModel = ForMethod(session, Heal);
        await viewModel.LoadCommand.ExecuteAsync(null);

        await viewModel.Il.ReloadCommand.ExecuteAsync(null);
        await WaitForAsync(viewModel, () => BothReady(viewModel));

        Assert.Equal([folder], _code.Invalidations);
        Assert.Equal(2, _code.Decompilations.Count);
    });

    [Fact]
    public Task A_hook_that_leaves_the_project_gives_Failed_and_comes_back_on_undo() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var hook = Hook("OnHeal", 0);
        var session = await OpenAsync(folder, hook, Hook("Other", 0, CorpusGame.Update));
        var viewModel = ForHook(session, hook);
        await viewModel.LoadCommand.ExecuteAsync(null);

        session.Apply("remove", EditorCorpus.Remove(hook.Id));

        Assert.Equal(CodeViewState.Failed, viewModel.State);
        Assert.Contains("no longer", viewModel.Message, StringComparison.Ordinal);
        Assert.Empty(viewModel.Text);
        Assert.Null(viewModel.Key);
        Assert.Null(viewModel.InjectionLine);

        session.Undo();
        await WaitForAsync(viewModel, () => BothReady(viewModel));

        Assert.NotNull(viewModel.InjectionLine);
    });

    [Fact]
    public Task A_hook_moved_to_another_method_loads_that_method() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var hook = Hook("OnHeal", 0);
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);
        await viewModel.LoadCommand.ExecuteAsync(null);

        session.Apply("method", project => HookEdits.UpdateSimple(project, hook.Id, h => h with { Signature = CorpusGame.Update }));
        await WaitForAsync(viewModel, () => BothReady(viewModel));

        Assert.Equal(CorpusGame.Update, viewModel.Key!.Value.Signature);
        Assert.Contains("Health++", viewModel.Text, StringComparison.Ordinal);
        Assert.Equal((await CodeOfAsync(folder, CorpusGame.Update)).InstructionCount, viewModel.Il.Rows.Length);
    });

    [Fact]
    public Task Dispose_cancels_the_load_and_stops_following_the_session() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var pending = HoldDecompiles();
        var hook = Hook("OnHeal", 0);
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);
        var load = viewModel.LoadCommand.ExecuteAsync(null);
        Assert.Equal(1, _code.ListenerCount);

        viewModel.Dispose();
        viewModel.Dispose();

        Assert.True(pending[0].Token.IsCancellationRequested);
        Assert.Equal(0, _code.ListenerCount);
        pending[0].Answer.SetResult(Answer("late"));
        await load.WaitAsync(_timeout, Token);
        Assert.Equal(CodeViewState.Loading, viewModel.State);
        Assert.Empty(viewModel.Text);

        session.Apply("folder", project => project with { TargetDirectory = _temp.Combine("elsewhere") });
        await viewModel.LoadCommand.ExecuteAsync(null);
        await viewModel.ReloadCommand.ExecuteAsync(null);
        Assert.Single(pending);
    });

    // ------------------------------------------------------------------------------------------------------------------------ what the pane says about itself

    [Fact]
    public Task The_state_text_says_what_code_is_shown() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var first = Hook("First", 0);
        var second = Hook("Second", 0, order: 1);
        var session = await OpenAsync(folder, first, second);
        var ofFirst = ForHook(session, first);
        var ofSecond = ForHook(session, second);
        var ofMethod = ForMethod(session, Heal);
        var ofUnhooked = ForMethod(session, Heal with { Signature = CorpusGame.Update });
        Assert.Null(ofFirst.StateText);
        foreach (var viewModel in new[] { ofFirst, ofSecond, ofMethod, ofUnhooked })
        {
            await viewModel.LoadCommand.ExecuteAsync(null);
        }

        Assert.Equal("No earlier hooks on this method", ofFirst.StateText);
        Assert.Equal("The untouched game method", ofSecond.StateText);
        Assert.Equal("The untouched game method", ofMethod.StateText);
        Assert.Equal("No hooks applied", ofUnhooked.StateText);

        // A hook that a patch run leaves out is not an earlier hook.
        session.Apply("disable", project => HookEdits.UpdateSimple(project, first.Id, hook => hook with { Disabled = true }));
        Assert.Equal("No earlier hooks on this method", ofSecond.StateText);
        session.Apply("flag", project => HookEdits.UpdateSimple(project, first.Id, hook => hook with { Disabled = false, Flagged = true }));
        Assert.Equal("No earlier hooks on this method", ofSecond.StateText);

        session.Apply("folder", project => project with { TargetDirectory = string.Empty });
        await WaitForAsync(ofFirst, () => ofFirst.State == CodeViewState.GameFolderNotSet);
        Assert.Null(ofFirst.StateText);
    });

    [Fact]
    public Task One_message_when_the_project_has_no_game_folder() => UiThread.RunAsync(async () =>
    {
        var hook = Hook("OnHeal", 0);
        var session = await OpenAsync(string.Empty, hook);
        var viewModel = ForHook(session, hook);
        Assert.Null(viewModel.SharedMessage);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal("The project has no game folder. Set it in the project settings to see the code and the IL.", viewModel.SharedMessage);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task One_message_when_the_method_is_not_there(bool noAssembly) => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var hook = noAssembly
            ? Hook("OnHeal", 0) with { AssemblyName = "Missing.dll" }
            : Hook("OnHeal", 0, CorpusGame.Heal with { Name = "Missing" });
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        // The listing's reason: it names the method, the assembly and the folder.
        Assert.Equal(viewModel.Il.Message, viewModel.SharedMessage);
        Assert.Contains("Missing", viewModel.SharedMessage, StringComparison.Ordinal);
    });

    [Fact]
    public Task One_message_when_the_method_has_no_body_and_when_the_hook_is_gone() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var hook = Hook("OnDie", 0, _die);
        var session = await OpenAsync(folder, hook, Hook("OnHeal", 0));
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(viewModel.Message, viewModel.SharedMessage);
        Assert.Contains("abstract", viewModel.SharedMessage, StringComparison.Ordinal);

        session.Apply("remove", EditorCorpus.Remove(hook.Id));
        Assert.Equal("The hook is no longer in the project.", viewModel.SharedMessage);
    });

    [Fact]
    public Task No_shared_message_while_one_half_has_something_to_show() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        _code.OnDecompileAsync = (_, _, _) => ValueTask.FromResult(new DecompileResult(DecompileOutcome.Failed, "The decompiler failed.", null));
        var hook = Hook("OnHeal", 2);
        var session = await OpenAsync(folder, hook);
        var viewModel = ForHook(session, hook);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(CodeViewState.Failed, viewModel.State);
        Assert.Null(viewModel.SharedMessage);
    });

    // ------------------------------------------------------------------------------------------------------------------------ a fixed method

    [Fact]
    public Task ForMethod_ignores_hook_edits_and_still_marks_hooks_on_the_method() => UiThread.RunAsync(async () =>
    {
        var folder = WriteGame();
        var code = await CodeOfAsync(folder);
        var first = Hook("First", EntryOf(code, "Health += amount;"));
        var second = Hook("Second", EntryOf(code, "return Health;"), order: 1);
        var session = await OpenAsync(folder, first, second);
        var viewModel = ForMethod(session, Heal);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(CodeViewState.Ready, viewModel.State);
        Assert.Equal([first.Id, second.Id], viewModel.Markers.Select(static marker => marker.HookId));
        Assert.Null(viewModel.InjectionLine);
        Assert.Null(viewModel.InjectionNote);
        Assert.Null(viewModel.Il.InjectionIndex);
        Assert.Null(viewModel.Il.Message);

        SetIndex(session, first.Id, EntryOf(code, "return Health;"));
        session.Apply("remove", EditorCorpus.Remove(second.Id));

        var marker = Assert.Single(viewModel.Markers);
        Assert.Equal((first.Id, LineOf(code, "return Health;")), (marker.HookId, marker.Line));
        Assert.Null(viewModel.Il.InjectionIndex);
        Assert.Single(_code.Decompilations);

        var other = WriteGame("other");
        session.Apply("folder", project => project with { TargetDirectory = other });
        await WaitForAsync(viewModel, () => _code.Decompilations.Count == 2 && BothReady(viewModel));
        Assert.Equal(other, _code.Decompilations[1].GameFolder);
    });

    [Fact]
    public Task Rejects_null_arguments_and_a_hook_the_project_does_not_have() => UiThread.RunAsync(async () =>
    {
        var session = await OpenAsync(WriteGame());
        var unknown = new HookId("0000000000000000");

        Assert.Throws<ArgumentException>(() => MethodCodeViewModel.ForHook(unknown, session, _code, _assemblies));
        Assert.Throws<ArgumentNullException>(() => MethodCodeViewModel.ForMethod(default, session, _code, _assemblies));
        Assert.Throws<ArgumentNullException>(() => MethodCodeViewModel.ForMethod(Heal, null!, _code, _assemblies));
        Assert.Throws<ArgumentNullException>(() => MethodCodeViewModel.ForMethod(Heal, session, null!, _assemblies));
        Assert.Throws<ArgumentNullException>(() => MethodCodeViewModel.ForMethod(Heal, session, _code, null!));
        Assert.Throws<ArgumentNullException>(() => MethodCodeViewModel.ForHook(unknown, null!, _code, _assemblies));
        Assert.Equal(0, _code.ListenerCount);
    });

    // ------------------------------------------------------------------------------------------------------------------------ real data

    [Fact]
    public Task Real_Rust_hooks_show_their_code_and_their_place() => UiThread.RunAsync(async () =>
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        var session = await ProjectSession.OpenAsync(opj, Token);
        session.Apply("game folder", project => project with { TargetDirectory = managed });
        var hooks = session.Resolved.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static resolved => resolved.Hook)
            .Where(static hook => hook.TypeName == "WireTool" && hook.Signature.Name == "AttemptClearSlot").ToList();
        var viewModel = ForHook(session, hooks[0]);

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(CodeViewState.Ready, viewModel.State);
        Assert.Equal(MethodListingState.Ready, viewModel.Il.State);
        Assert.True(viewModel.InjectionLine is not null || viewModel.InjectionNote is not null);
        Assert.Equal(viewModel.InjectionLine is null, viewModel.Il.InjectionIndex is null);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{viewModel.LineCount} lines, {viewModel.Il.Rows.Length} instructions, injection line {viewModel.InjectionLine}, {viewModel.Markers.Length} markers.\n{viewModel.InjectionNote}\n{viewModel.MarkersNote}");
    });

    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }
}
