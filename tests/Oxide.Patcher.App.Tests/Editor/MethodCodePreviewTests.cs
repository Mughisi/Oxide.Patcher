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
/// What the views of a method show of the hooks that are applied before the one that is open.
/// </summary>
public sealed class MethodCodePreviewTests : IDisposable
{
    private const string _asItIs = "As it is when this hook goes in";
    private const string _untouched = "The untouched game method";
    private const string _noEarlier = "No earlier hooks on this method";
    private const string _reading = "The method is being read.";

    private readonly TempDirectory _temp = new();
    private readonly GameCodeService _code = new();
    private readonly GameAssemblyService _assemblies = new();
    private readonly MethodPreviewService _real;
    private readonly FakeMethodPreviewService _previews = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly List<IDisposable> _disposables = [];

    public MethodCodePreviewTests()
    {
        _real = new MethodPreviewService(_code);
        _previews.OnPreview = _real.PreviewAsync;
        _previews.OnWeave = _real.WeaveAsync;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MethodKey Heal => new(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal);

    private static MethodKey Update => new(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Update);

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

    // ------------------------------------------------------------------------------------------------------------------------ the hooks in the lines

    private static string[] Headers(MethodCodeViewModel viewModel) =>
        [.. viewModel.CodeLines.Where(static line => line.Kind == CodeLineKind.HookHeader).Select(static line => line.Text + " | " + line.Detail![..line.Detail!.IndexOf(' ', StringComparison.Ordinal)])];

    private static string[] OwnLines(MethodCodeViewModel viewModel) =>
        [.. viewModel.CodeLines.Where(static line => line.Kind == CodeLineKind.OwnHook).Select(static line => line.Text.Trim())];

    // The call the followed hook inserts is written as the calls of the other rows are.
    private static void AssertShortCall(MethodCodeViewModel viewModel)
    {
        var call = viewModel.Il.Lines.Single(static row => row.Kind == IlRowKind.OwnHook && row.OpCode == "call");
        Assert.Contains("Oxide.Core", call.Operand, StringComparison.Ordinal);
        Assert.StartsWith("CallHook(string", call.ShortOperand, StringComparison.Ordinal);
    }

    private static string[] OwnRows(MethodCodeViewModel viewModel) =>
        [.. viewModel.Il.Lines.Where(static row => row.Kind == IlRowKind.OwnHook).Select(static row => row.OpCode)];

    [Fact]
    public Task The_lines_and_the_rows_show_the_earlier_hook_and_the_followed_one() => UiThread.RunAsync(async () =>
    {
        var earlier = Hook("A");
        var own = Hook("B", 1);
        var session = await OpenAsync(earlier, own);

        var viewModel = await LoadAsync(ForHook(session, own));

        Assert.Equal(["A | hook", "B | this"], Headers(viewModel));
        Assert.Equal(["Interface.CallHook(\"B\");"], OwnLines(viewModel));
        Assert.Equal(viewModel.Text.Split('\n'), viewModel.CodeLines.Where(static line => line.SourceLine is not null).Select(static line => line.Text));
        Assert.Equal(["ldstr", "call", "pop"], OwnRows(viewModel));
        Assert.Equal(viewModel.Il.Rows, viewModel.Il.Lines.Where(static row => row.Index >= 0));
        Assert.Equal(["A", "B"], viewModel.Il.Lines.Where(static row => row.Kind == IlRowKind.HookHeader).Select(static row => row.HookName!));
        Assert.Empty(_previews.Weaves);
        AssertShortCall(viewModel);
    });

    [Fact]
    public Task An_edit_of_the_followed_hook_alone_weaves_it_again_and_keeps_the_list() => UiThread.RunAsync(async () =>
    {
        var earlier = Hook("A");
        var own = Hook("B", 1);
        var session = await OpenAsync(earlier, own);
        var viewModel = await LoadAsync(ForHook(session, own));
        var previews = _previews.Requests.Count;
        var lines = viewModel.Il.Lines;

        Edit(session, own.Id, hook => hook with { ArgumentBehavior = ArgumentBehavior.JustThis });
        await viewModel.WeaveWork;

        Assert.Equal(["Interface.CallHook(\"B\", this);"], OwnLines(viewModel));
        Assert.Contains("ldarg_0", OwnRows(viewModel));
        Assert.Same(lines, viewModel.Il.Lines);
        Assert.Equal(previews, _previews.Requests.Count);
        Assert.Single(_previews.Weaves);
        AssertShortCall(viewModel);
    });

    [Fact]
    public Task Without_earlier_hooks_what_the_followed_hook_inserts_is_woven_for_the_rows() => UiThread.RunAsync(async () =>
    {
        var own = Hook("B");
        var session = await OpenAsync(own);

        var viewModel = await LoadAsync(ForHook(session, own));

        Assert.Equal(["B | this"], Headers(viewModel));
        Assert.Equal(["ldstr", "call", "pop"], OwnRows(viewModel));
        Assert.Empty(_previews.Requests);
        AssertShortCall(viewModel);
    });

    [Fact]
    public Task A_deleted_earlier_hook_leaves_no_lines_or_rows_while_the_preview_is_made_again() => UiThread.RunAsync(async () =>
    {
        var gone = Hook("OnGone");
        var kept = Hook("OnKept", order: 1);
        var own = Hook("OnOwn", order: 2);
        var session = await OpenAsync(gone, kept, own);
        var held = HoldPreviews();
        var viewModel = ForHook(session, own);
        var load = viewModel.LoadCommand.ExecuteAsync(null);
        await WaitForAsync(() => held.Count == 1 && viewModel.Il.State == MethodListingState.Ready);
        await held[0].Answer();
        await load;
        await viewModel.WeaveWork;
        Assert.Contains(viewModel.CodeLines, line => line.Hook == gone.Id);

        session.Apply("delete", project => HookEdits.RemoveHook(project, gone.Id));
        await viewModel.WeaveWork;

        // The preview of the project without the hook is still being made.
        Assert.Equal(2, held.Count);
        Assert.DoesNotContain(viewModel.CodeLines, line => line.Hook == gone.Id || line.Text.Contains("OnGone", StringComparison.Ordinal));
        Assert.DoesNotContain(viewModel.Il.Lines, row => row.Hook == gone.Id || row.Operand.Contains("OnGone", StringComparison.Ordinal));
        Assert.Contains(viewModel.Il.Lines, row => row.Kind == IlRowKind.HookHeader && row.Hook == kept.Id);
    });

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    // The game is compiled for debugging: instruction 0 of Heal is the brace that opens the method, and its first statement starts at 1.
    private static SimpleHook Hook(string name, int order = 0, int index = 1, IndexBase indexBase = IndexBase.Original) =>
        CorpusGame.Simple(name, CorpusGame.Heal, index) with { Order = order, IndexBase = indexBase };

    private static ModifyHook Modify(string name, int order, int index, params InstructionData[] instructions) =>
        new(HookId.From(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, name), name, name, null, null, CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, "hash", false, null, null, order, null)
        {
            InjectionIndex = index,
            IndexBase = IndexBase.Original,
            Instructions = [.. instructions],
        };

    private async Task<ProjectSession> OpenAsync(params HookDefinition[] hooks)
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        var project = new Project("Preview", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [.. hooks], [], [])])]);

        return await EditorCorpus.OpenAsync(_temp, project, "project", Token);
    }

    private MethodCodeViewModel ForHook(ProjectSession session, HookDefinition hook)
    {
        var viewModel = MethodCodeViewModel.ForHook(hook.Id, session, _code, _assemblies, _previews);
        _disposables.Add(viewModel);

        return viewModel;
    }

    private MethodCodeViewModel ForMethod(ProjectSession session, MethodKey key)
    {
        var viewModel = MethodCodeViewModel.ForMethod(key, session, _code, _assemblies, _previews);
        _disposables.Add(viewModel);

        return viewModel;
    }

    private static async Task<MethodCodeViewModel> LoadAsync(MethodCodeViewModel viewModel)
    {
        await viewModel.LoadCommand.ExecuteAsync(null);

        return viewModel;
    }

    private static void Edit(ProjectSession session, HookId id, Func<SimpleHook, SimpleHook> edit) =>
        session.Apply("edit", project => HookEdits.UpdateSimple(project, id, edit));

    private static SimpleHook HookOf(ProjectSession session, HookDefinition hook) => (SimpleHook)HookEdits.Find(session.Project, hook.Id)!.Value.Hook;

    private static int LineOf(MethodCodeViewModel viewModel, string part)
    {
        var line = Array.FindIndex(viewModel.Text.Split('\n'), text => text.Contains(part, StringComparison.Ordinal)) + 1;
        Assert.True(line > 0, $"'{part}' is not in:\n{viewModel.Text}");

        return line;
    }

    /// <summary>
    /// The row of the method with the hooks before <paramref name="before"/> that is an instruction of the game.
    /// </summary>
    private async Task<int> RowOfAsync(ProjectSession session, HookId? before, int originalIndex)
    {
        var previewed = await _real.PreviewAsync(session, session.Project.TargetDirectory, Heal, before, Token);

        return previewed.Preview!.Rows.Single(row => row.OriginalIndex == originalIndex).Instruction.Index;
    }

    private async Task<int> OriginalEntryOfAsync(ProjectSession session, string part)
    {
        var result = await _code.DecompileAsync(session.Project.TargetDirectory, Heal, Token);
        var line = Array.FindIndex(result.Method!.Text.Split('\n'), text => text.Contains(part, StringComparison.Ordinal)) + 1;

        return result.Method.StatementAtLine(line)!.EntryInstruction!.Value;
    }

    /// <summary>
    /// Makes every preview wait until the test answers it, with what the real service says at the time of the request.
    /// </summary>
    private List<(Func<Task> Answer, CancellationToken Token)> HoldPreviews()
    {
        var held = new List<(Func<Task>, CancellationToken)>();
        _previews.OnPreview = (session, folder, method, before, ct) =>
        {
            // Asked at once, so that it is the project as it is now, and not to be cancelled: the view-model must not rely on the service for that.
            var real = _real.PreviewAsync(session, folder, method, before, CancellationToken.None).AsTask();
            var answer = new TaskCompletionSource<PreviewedMethod>();
            held.Add((async () => answer.SetResult(await real), ct));

            return new ValueTask<PreviewedMethod>(answer.Task);
        };

        return held;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 3000 && !condition(); i++)
        {
            await Task.Delay(10, Token);
        }

        Assert.True(condition());
    }

    // ------------------------------------------------------------------------------------------------------------------------ loading

    [Fact]
    public Task The_original_shows_at_once_and_the_earlier_hooks_follow() => UiThread.RunAsync(async () =>
    {
        var earlier = Hook("OnEarlier");
        var own = Hook("OnOwn", order: 1);
        var session = await OpenAsync(earlier, own);
        var held = HoldPreviews();
        var viewModel = ForHook(session, own);

        var load = viewModel.LoadCommand.ExecuteAsync(null);
        await WaitForAsync(() => held.Count == 1 && viewModel.Il.State == MethodListingState.Ready);

        Assert.Equal(CodeViewState.Ready, viewModel.State);
        Assert.Equal(CodeVersion.WithHooks, viewModel.Version);
        Assert.True(viewModel.CanChooseVersion);
        Assert.DoesNotContain("CallHook", viewModel.Text, StringComparison.Ordinal);
        Assert.Equal(_untouched, viewModel.VersionNote);
        Assert.Null(viewModel.Preview);
        var originalText = viewModel.Text;
        var originalRows = viewModel.Il.Rows.Length;

        await held[0].Answer();
        await load;

        Assert.Contains("CallHook(\"OnEarlier\"", viewModel.Text, StringComparison.Ordinal);
        Assert.Equal(viewModel.Text.Split('\n').Length, viewModel.LineCount);
        Assert.Equal(_asItIs, viewModel.VersionNote);
        Assert.Equal(viewModel.VersionNote, viewModel.StateText);
        Assert.Equal(viewModel.Preview!.Rows.Length, viewModel.Il.Rows.Length);
        Assert.True(viewModel.Il.Rows.Length > originalRows);
        Assert.Equal(LineOf(viewModel, "Health += amount"), viewModel.InjectionLine);
        var marker = Assert.Single(viewModel.Markers);
        Assert.Equal((earlier.Id, LineOf(viewModel, "OnEarlier")), (marker.HookId, marker.Line));
        Assert.Null(viewModel.MarkersNote);

        viewModel.Version = CodeVersion.Original;

        Assert.Equal(originalText, viewModel.Text);
        Assert.Equal(originalRows, viewModel.Il.Rows.Length);
        Assert.Equal(_untouched, viewModel.VersionNote);
        Assert.Equal(LineOf(viewModel, "Health += amount"), viewModel.InjectionLine);
        Assert.Equal(1, viewModel.Il.InjectionIndex);

        viewModel.Version = CodeVersion.WithHooks;

        Assert.Contains("OnEarlier", viewModel.Text, StringComparison.Ordinal);
        Assert.Equal(_asItIs, viewModel.VersionNote);
        Assert.Single(held);
    });

    [Fact]
    public Task Without_earlier_hooks_no_preview_is_asked_for_the_code() => UiThread.RunAsync(async () =>
    {
        var first = Hook("OnFirst");
        var session = await OpenAsync(first, Hook("OnLater", order: 1));

        var hook = await LoadAsync(ForHook(session, first));
        var unhooked = await LoadAsync(ForMethod(session, Update));

        Assert.Empty(_previews.Requests);
        Assert.Equal(_noEarlier, hook.VersionNote);
        Assert.Equal("No hooks applied", unhooked.VersionNote);
        Assert.False(hook.CanChooseVersion);
        Assert.False(unhooked.CanChooseVersion);
        Assert.Null(hook.Preview);
        Assert.DoesNotContain("CallHook", hook.Text, StringComparison.Ordinal);
    });

    // ------------------------------------------------------------------------------------------------------------------------ notes

    [Fact]
    public Task The_note_counts_what_is_not_shown() => UiThread.RunAsync(async () =>
    {
        var disabled = Hook("OnDisabled") with { Disabled = true };
        var flagged = Hook("OnFlagged", order: 1) with { Flagged = true };
        var skipped = Hook("OnClone", order: 2) with { BaseHookName = "OnFlagged" };
        var applied = Hook("OnApplied", order: 3);
        var own = Hook("OnOwn", order: 4);
        var session = await OpenAsync(disabled, flagged, skipped, applied, own);
        const string left = " · 1 disabled, not shown · 1 flagged, in the C# only · 1 could not be applied, not shown";

        var hook = await LoadAsync(ForHook(session, own));
        var method = await LoadAsync(ForMethod(session, Heal));

        Assert.Equal(_asItIs + left, hook.VersionNote);
        Assert.Equal("2 hooks applied" + left, method.VersionNote);
        Assert.Null(_previews.Requests[^1].Before);
        Assert.Contains("OnOwn", method.Text, StringComparison.Ordinal);

        // The untouched method has no flagged hook drawn into it.
        hook.Version = CodeVersion.Original;

        Assert.Equal(_untouched + " · 1 disabled, not shown · 1 flagged, not shown · 1 could not be applied, not shown", hook.VersionNote);
    });

    [Theory]
    [InlineData(true, false, " · 1 disabled, not shown")]
    [InlineData(false, true, " · 1 flagged, in the C# only")]
    public Task With_every_earlier_hook_left_out_there_is_none(bool disabled, bool flagged, string left) => UiThread.RunAsync(async () =>
    {
        var own = Hook("OnOwn", order: 1);
        var session = await OpenAsync(Hook("OnEarlier") with { Disabled = disabled, Flagged = flagged }, own);

        var viewModel = await LoadAsync(ForHook(session, own));

        Assert.Equal(_noEarlier + left, viewModel.VersionNote);
        Assert.False(viewModel.CanChooseVersion);
        Assert.Empty(_previews.Requests);
    });

    [Fact]
    public Task One_applied_hook_is_told_as_one() => UiThread.RunAsync(async () =>
    {
        var session = await OpenAsync(Hook("OnEarlier"));

        var viewModel = await LoadAsync(ForMethod(session, Heal));

        Assert.Equal("1 hook applied", viewModel.VersionNote);
    });

    // ------------------------------------------------------------------------------------------------------------------------ following

    [Fact]
    public Task An_edit_of_an_earlier_hook_reloads_the_view_and_keeps_the_scroll_line() => UiThread.RunAsync(async () =>
    {
        var earlier = Hook("OnEarlier");
        var own = Hook("OnOwn", order: 1);
        var session = await OpenAsync(earlier, own);
        var viewModel = await LoadAsync(ForHook(session, own));
        var line = LineOf(viewModel, "return Health");
        viewModel.SelectLineCommand.Execute(line);
        var texts = new List<string>();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MethodCodeViewModel.Text))
            {
                texts.Add(viewModel.Text);
            }
        };
        var held = HoldPreviews();

        Edit(session, earlier.Id, hook => hook with { HookName = "OnRenamed" });

        // What was on show stays until the new code is there, but nothing is picked from it.
        Assert.Contains("OnEarlier", viewModel.Text, StringComparison.Ordinal);
        Assert.Empty(texts);
        Assert.Null(viewModel.Preview);
        Assert.Equal(line, viewModel.SelectedLine);
        Assert.Equal(_reading, viewModel.HookHereNote);
        Assert.False(viewModel.HookHereCommand.CanExecute(null));

        await held[0].Answer();
        await viewModel.PreviewWork;

        Assert.Contains("OnRenamed", Assert.Single(texts), StringComparison.Ordinal);
        Assert.Equal(line, viewModel.SelectedLine);
        Assert.Null(viewModel.HookHereNote);
        Assert.NotNull(viewModel.Preview);
    });

    [Fact]
    public Task A_superseded_preview_is_not_shown() => UiThread.RunAsync(async () =>
    {
        var earlier = Hook("OnEarlier");
        var own = Hook("OnOwn", order: 1);
        var session = await OpenAsync(earlier, own);
        var viewModel = await LoadAsync(ForHook(session, own));
        var held = HoldPreviews();

        Edit(session, earlier.Id, hook => hook with { HookName = "OnSecond" });
        var superseded = viewModel.PreviewWork;
        Edit(session, earlier.Id, hook => hook with { HookName = "OnThird" });
        await held[1].Answer();
        await viewModel.PreviewWork;
        await held[0].Answer();
        await superseded;

        Assert.True(held[0].Token.IsCancellationRequested);
        Assert.Contains("OnThird", viewModel.Text, StringComparison.Ordinal);
        Assert.NotNull(viewModel.Preview);
    });

    [Fact]
    public Task When_the_preview_fails_the_original_stays_with_the_reason() => UiThread.RunAsync(async () =>
    {
        var own = Hook("OnOwn", order: 1);
        var session = await OpenAsync(Hook("OnEarlier"), own);
        _previews.OnPreview = (_, _, _, _, _) => ValueTask.FromResult(new PreviewedMethod(null, null, "The method could not be woven."));

        var viewModel = await LoadAsync(ForHook(session, own));

        Assert.Equal(CodeViewState.Ready, viewModel.State);
        Assert.Contains("Health += amount", viewModel.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("CallHook", viewModel.Text, StringComparison.Ordinal);
        Assert.Equal("The earlier hooks are not shown. The method could not be woven.", viewModel.Message);
        Assert.Equal(_untouched, viewModel.VersionNote);
        Assert.Null(viewModel.Preview);
    });

    [Fact]
    public Task A_disabled_earlier_hook_takes_the_original_back_and_a_forgotten_folder_is_read_again() => UiThread.RunAsync(async () =>
    {
        var earlier = Hook("OnEarlier");
        var own = Hook("OnOwn", order: 1);
        var session = await OpenAsync(earlier, own);
        var viewModel = await LoadAsync(ForHook(session, own));

        Edit(session, earlier.Id, hook => hook with { Disabled = true });

        Assert.DoesNotContain("CallHook", viewModel.Text, StringComparison.Ordinal);
        Assert.Null(viewModel.Preview);
        Assert.False(viewModel.CanChooseVersion);
        Assert.Equal(_noEarlier + " · 1 disabled, not shown", viewModel.VersionNote);

        session.Undo();
        await viewModel.PreviewWork;
        Assert.Contains("OnEarlier", viewModel.Text, StringComparison.Ordinal);

        var asked = _previews.Requests.Count;
        _code.Invalidate(session.Project.TargetDirectory);
        await WaitForAsync(() => _previews.Requests.Count > asked && viewModel.Preview is not null);

        Assert.Contains("OnEarlier", viewModel.Text, StringComparison.Ordinal);
        Assert.Equal(viewModel.Preview!.Rows.Length, viewModel.Il.Rows.Length);
    });

    // ------------------------------------------------------------------------------------------------------------------------ places

    [Fact]
    public Task The_injection_row_of_a_Modified_hook_is_marked_behind_earlier_hooks() => UiThread.RunAsync(async () =>
    {
        var earlier = Hook("OnEarlier");
        var own = Hook("OnOwn", order: 1, indexBase: IndexBase.Modified);
        var session = await OpenAsync(earlier, own);
        var row = await RowOfAsync(session, own.Id, originalIndex: 1);
        Edit(session, own.Id, hook => hook with { InjectionIndex = row });

        var viewModel = await LoadAsync(ForHook(session, own));

        Assert.True(row > 1);
        Assert.Equal(LineOf(viewModel, "Health += amount"), viewModel.InjectionLine);
        Assert.Null(viewModel.InjectionNote);
        Assert.Equal(row, viewModel.Il.InjectionIndex);
        Assert.True(viewModel.Il.Rows[row].IsInjectionPoint);
        Assert.Null(viewModel.Il.Message);

        viewModel.Version = CodeVersion.Original;

        Assert.Equal(1, viewModel.Il.InjectionIndex);
        Assert.Equal(LineOf(viewModel, "Health += amount"), viewModel.InjectionLine);
        Assert.Null(viewModel.InjectionNote);
    });

    [Fact]
    public Task Scope_uses_the_shown_body() => UiThread.RunAsync(async () =>
    {
        var adds = Modify(
            "A",
            order: 0,
            index: 1,
            new InstructionData("ldarg_0", OpType.None, null, false),
            new InstructionData("ldfld", OpType.Field, "Game|Game.Player|Health", false),
            new InstructionData("stloc_1", OpType.None, null, false));
        var own = Hook("OnOwn", order: 1);
        var session = await OpenAsync(adds, own);

        var viewModel = await LoadAsync(ForHook(session, own));

        var added = Assert.Single(viewModel.Scope.Rows, row => row.Token == "l1");
        Assert.Equal("local l1, added by A", added.Note);
        Assert.True(added.IsAvailable);
        Assert.DoesNotContain("added by", viewModel.Scope.Rows.Single(row => row.Token == "l0").Note, StringComparison.Ordinal);

        viewModel.Version = CodeVersion.Original;

        Assert.DoesNotContain(viewModel.Scope.Rows, row => row.Token == "l1");
    });

    [Fact]
    public Task An_IL_hook_reads_its_branch_targets_in_the_shown_body() => UiThread.RunAsync(async () =>
    {
        var jumps = Modify("OnJump", order: 1, index: 1, new InstructionData("br", OpType.Instruction, "2", false));
        var session = await OpenAsync(Hook("OnEarlier"), jumps);
        using var shell = Shell(session);
        var editor = new ModifyHookEditorViewModel(jumps.Id, session, shell.ApplyEdit, _dialogs) { OriginalCode = ForHook(session, jumps) };
        _disposables.Add(editor);

        await editor.OriginalCode!.LoadCommand.ExecuteAsync(null);

        var target = editor.OriginalCode.Il.Rows[2];
        Assert.Equal($"→ #2 in the IL: {target.OpCode} {target.ShortOperand}".TrimEnd(), editor.Instructions[0].OperandHint);
    });

    // ------------------------------------------------------------------------------------------------------------------------ moving a hook

    [Theory]
    [InlineData(IndexBase.Original)]
    [InlineData(IndexBase.Modified)]
    public Task A_hook_moved_by_line_behind_an_earlier_hook_is_stored_as_what_it_counts(IndexBase indexBase) => UiThread.RunAsync(async () =>
    {
        var own = Hook("OnOwn", order: 1, indexBase: indexBase);
        var session = await OpenAsync(Hook("OnEarlier"), own);
        var last = await OriginalEntryOfAsync(session, "return Health");
        var lastRow = await RowOfAsync(session, own.Id, last);
        if (indexBase == IndexBase.Modified)
        {
            var first = await RowOfAsync(session, own.Id, originalIndex: 1);
            Edit(session, own.Id, hook => hook with { InjectionIndex = first });
        }

        var editor = await EditorOfAsync(session, own);
        var pane = editor.OriginalCode!;
        Assert.True(editor.Where.ShowsLine);
        Assert.Equal($"line {LineOf(pane, "Health += amount")}", editor.Where.PositionText);

        pane.SelectLineCommand.Execute(LineOf(pane, "return Health"));
        editor.OriginalCode!.HookAtSelectionCommand.Execute(null);

        Assert.Equal((indexBase == IndexBase.Original ? last : lastRow, indexBase), (HookOf(session, own).InjectionIndex, HookOf(session, own).IndexBase));
        Assert.Equal($"line {LineOf(pane, "return Health")}", editor.Where.PositionText);
        Assert.False(editor.HasPendingEdits);
        Assert.Equal(HookOf(session, own).InjectionIndex, editor.InjectionIndex);

        session.Undo();
        Assert.Equal((own.IndexBase, $"line {LineOf(pane, "Health += amount")}"), (HookOf(session, own).IndexBase, editor.Where.PositionText));
    });

    [Fact]
    public Task A_place_in_the_code_of_an_earlier_hook_counts_the_shown_body() => UiThread.RunAsync(async () =>
    {
        var own = Hook("OnOwn", order: 1);
        var session = await OpenAsync(Hook("OnEarlier"), own);
        var editor = await EditorOfAsync(session, own);
        var pane = editor.OriginalCode!;

        pane.SelectLineCommand.Execute(LineOf(pane, "CallHook"));
        var row = pane.HighlightedIlIndexes!.Value.From;

        // The first line of the code of the earlier hook: the place before it.
        Assert.Null(pane.HookHereNote);
        Assert.False(pane.HookHereCommand.CanExecute(null));
        Assert.True(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
        editor.OriginalCode!.HookAtSelectionCommand.Execute(null);

        Assert.Equal((row, IndexBase.Modified), (HookOf(session, own).InjectionIndex, HookOf(session, own).IndexBase));
    });

    [Theory]
    [InlineData(IndexBase.Original)]
    [InlineData(IndexBase.Modified)]
    public Task A_pick_in_the_original_is_translated(IndexBase indexBase) => UiThread.RunAsync(async () =>
    {
        var own = Hook("OnOwn", order: 1, indexBase: indexBase);
        var session = await OpenAsync(Hook("OnEarlier"), own);
        var last = await OriginalEntryOfAsync(session, "return Health");
        var lastRow = await RowOfAsync(session, own.Id, last);
        if (indexBase == IndexBase.Modified)
        {
            var first = await RowOfAsync(session, own.Id, originalIndex: 1);
            Edit(session, own.Id, hook => hook with { InjectionIndex = first });
        }

        var editor = await EditorOfAsync(session, own);
        var pane = editor.OriginalCode!;
        pane.Version = CodeVersion.Original;

        pane.SelectLineCommand.Execute(LineOf(pane, "return Health"));
        editor.OriginalCode!.HookAtSelectionCommand.Execute(null);

        Assert.Equal((indexBase == IndexBase.Original ? last : lastRow, indexBase), (HookOf(session, own).InjectionIndex, HookOf(session, own).IndexBase));
    });

    [Theory]
    [InlineData(CodeVersion.WithHooks)]
    [InlineData(CodeVersion.Original)]
    public Task Without_Oxide_Core_a_hook_that_counts_the_earlier_ones_is_not_moved(CodeVersion version) => UiThread.RunAsync(async () =>
    {
        var own = Hook("OnOwn", order: 1, indexBase: IndexBase.Modified);
        var session = await OpenAsync(Hook("OnEarlier"), own);
        File.Delete(Path.Combine(session.Project.TargetDirectory, "Oxide.Core.dll"));

        var editor = await EditorOfAsync(session, own);
        var pane = editor.OriginalCode!;
        pane.Version = version;

        Assert.True(pane.Preview!.IsIncomplete);
        Assert.False(editor.Where.ShowsLine);
        Assert.Contains("The number counts the method with the earlier hooks applied", editor.Where.Note, StringComparison.Ordinal);
        Assert.Null(pane.Il.InjectionIndex);
        Assert.Null(pane.InjectionLine);
        Assert.False(editor.Where.IsTargetCode);
        Assert.Equal("The earlier hooks cannot be applied, so it is not known which instruction this number means.", editor.Where.TargetText);
        Assert.False(editor.Where.NextCommand.CanExecute(null));
        Assert.False(editor.Where.PreviousCommand.CanExecute(null));
        pane.SelectLineCommand.Execute(LineOf(pane, "return Health"));
        Assert.False(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
        Assert.False(session.CanUndo);
    });

    [Theory]
    [InlineData(CodeVersion.WithHooks)]
    [InlineData(CodeVersion.Original)]
    public Task Without_Oxide_Core_a_hook_that_counts_the_game_method_is_still_moved(CodeVersion version) => UiThread.RunAsync(async () =>
    {
        var own = Hook("OnOwn", order: 1);
        var session = await OpenAsync(Hook("OnEarlier"), own);
        File.Delete(Path.Combine(session.Project.TargetDirectory, "Oxide.Core.dll"));
        var last = await OriginalEntryOfAsync(session, "return Health");

        var editor = await EditorOfAsync(session, own);
        var pane = editor.OriginalCode!;
        pane.Version = version;
        pane.SelectLineCommand.Execute(LineOf(pane, "return Health"));
        editor.OriginalCode!.HookAtSelectionCommand.Execute(null);

        Assert.Equal((last, IndexBase.Original), (HookOf(session, own).InjectionIndex, HookOf(session, own).IndexBase));
    });

    [Fact]
    public Task Without_a_preview_a_hook_behind_hooks_that_change_nothing_is_still_moved() => UiThread.RunAsync(async () =>
    {
        var own = Hook("OnOwn", order: 1, indexBase: IndexBase.Modified);
        var session = await OpenAsync(Modify("Nothing", order: 0, index: 1), own);
        var last = await OriginalEntryOfAsync(session, "return Health");
        _previews.OnPreview = (_, _, _, _, _) => ValueTask.FromResult(new PreviewedMethod(null, null, "The method could not be woven."));

        var editor = await EditorOfAsync(session, own);
        var pane = editor.OriginalCode!;
        pane.SelectLineCommand.Execute(LineOf(pane, "return Health"));
        editor.OriginalCode!.HookAtSelectionCommand.Execute(null);

        Assert.Equal((last, IndexBase.Modified), (HookOf(session, own).InjectionIndex, HookOf(session, own).IndexBase));
    });

    [Fact]
    public Task Nothing_is_moved_while_an_earlier_edit_is_read() => UiThread.RunAsync(async () =>
    {
        var earlier = Hook("OnEarlier");
        var own = Hook("OnOwn", order: 1);
        var session = await OpenAsync(earlier, own);
        var editor = await EditorOfAsync(session, own);
        var pane = editor.OriginalCode!;
        pane.SelectLineCommand.Execute(LineOf(pane, "return Health"));
        Assert.True(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
        Assert.True(editor.Where.NextCommand.CanExecute(null));
        var held = HoldPreviews();

        Edit(session, earlier.Id, hook => hook with { HookName = "OnRenamed" });

        Assert.False(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
        Assert.Equal(_reading, editor.OriginalCode!.LineOffer!.Help);
        Assert.False(editor.Where.NextCommand.CanExecute(null));
        Assert.False(editor.Where.PreviousCommand.CanExecute(null));
        Assert.False(editor.Where.CanInsertAfter);
        Assert.Equal(_reading, editor.Where.InsertBeforeHelp);
        Assert.Equal(_reading, editor.Where.InsertAfterHelp);

        await held[0].Answer();
        await pane.PreviewWork;

        Assert.True(editor.OriginalCode!.HookAtSelectionCommand.CanExecute(null));
    });

    [Fact]
    public Task Looking_changes_nothing() => UiThread.RunAsync(async () =>
    {
        var own = Hook("OnOwn", order: 1, indexBase: IndexBase.Modified);
        var session = await OpenAsync(Hook("OnEarlier"), own);
        var editor = await EditorOfAsync(session, own);

        editor.OriginalCode!.Version = CodeVersion.Original;
        editor.OriginalCode.Version = CodeVersion.WithHooks;

        Assert.False(session.CanUndo);
        Assert.False(session.IsDirty);
        Assert.False(editor.HasPendingEdits);
    });

    [Fact]
    public Task A_header_and_an_inserted_row_of_the_listing_select_nothing() => UiThread.RunAsync(async () =>
    {
        var own = Modify("OnIl", order: 1, index: 1);
        var session = await OpenAsync(Hook("OnEarlier"), own);
        var editor = await ModifyEditorOfAsync(session, own);
        var pane = editor.OriginalCode!;
        var selected = pane.SelectedLine;
        var drawn = pane.Il.Lines.Where(static row => row.Index < 0).ToList();
        Assert.Contains(drawn, static row => row.Kind == IlRowKind.HookHeader);

        foreach (var row in drawn)
        {
            pane.SelectIlRowCommand.Execute(row);
        }

        Assert.Equal(selected, pane.SelectedLine);
    });

    // ------------------------------------------------------------------------------------------------------------------------ following the earlier hooks

    [Fact]
    public Task The_marker_in_the_original_follows_an_edit_of_an_earlier_hook() => UiThread.RunAsync(async () =>
    {
        var nop = new InstructionData("nop", OpType.None, null, false);
        var earlier = Modify("Padding", order: 0, index: 1, nop);
        var own = Hook("OnOwn", order: 1, indexBase: IndexBase.Modified);
        var session = await OpenAsync(earlier, own);
        var last = await OriginalEntryOfAsync(session, "return Health");
        var row = await RowOfAsync(session, own.Id, last);
        Edit(session, own.Id, hook => hook with { InjectionIndex = row });
        var viewModel = await LoadAsync(ForHook(session, own));
        viewModel.Version = CodeVersion.Original;
        Assert.Equal(last, viewModel.Il.InjectionIndex);
        Assert.Equal(LineOf(viewModel, "return Health"), viewModel.InjectionLine);

        // One instruction more in front of it: the stored number now means the instruction before.
        session.Apply("pad", project => HookEdits.UpdateModify(project, earlier.Id, hook => hook with { Instructions = [nop, nop] }));
        await viewModel.PreviewWork;

        Assert.Equal(last - 1, viewModel.Il.InjectionIndex);
        Assert.True(viewModel.Il.Rows[last - 1].IsInjectionPoint);
        Assert.False(viewModel.Il.Rows[last].IsInjectionPoint);
        Assert.Equal(LineOf(viewModel, "Health += amount"), viewModel.InjectionLine);
    });

    [Fact]
    public Task An_earlier_hook_that_only_removes_is_marked_where_it_removed() => UiThread.RunAsync(async () =>
    {
        var removes = Modify("Trim", order: 0, index: 0) with { RemoveCount = 1 };
        var own = Hook("OnOwn", order: 1);
        var session = await OpenAsync(removes, own);

        var viewModel = await LoadAsync(ForHook(session, own));

        var marker = Assert.Single(viewModel.Markers);
        // Both are on the first instruction that follows what was taken away.
        Assert.Equal((removes.Id, viewModel.InjectionLine!.Value), (marker.HookId, marker.Line));
        Assert.Equal(0, marker.Placement.InstructionIndex);
        Assert.Null(viewModel.MarkersNote);
    });

    // ------------------------------------------------------------------------------------------------------------------------ arrows

    [Fact]
    public Task An_arrow_does_not_lead_to_an_instruction_an_earlier_hook_removes() => UiThread.RunAsync(async () =>
    {
        var removes = Modify("Trim", order: 0, index: 0) with { RemoveCount = 1 };
        var own = Modify("OnIl", order: 1, index: 1);
        var session = await OpenAsync(removes, own);
        var editor = await ModifyEditorOfAsync(session, own);
        editor.OriginalCode!.Version = CodeVersion.Original;

        Assert.False(editor.Where.PreviousCommand.CanExecute(null));
        Assert.True(editor.Where.NextCommand.CanExecute(null));
        editor.Where.NextCommand.Execute(null);

        var moved = (ModifyHook)HookEdits.Find(session.Project, own.Id)!.Value.Hook;
        Assert.Equal((2, IndexBase.Original), (moved.InjectionIndex, moved.IndexBase));
        Assert.False(editor.Where.PreviousCommand.CanExecute(null) && editor.OriginalCode.Il.InjectionIndex == 1);
    });

    [Fact]
    public Task Without_a_preview_the_arrows_that_could_store_nothing_are_off_and_not_named() => UiThread.RunAsync(async () =>
    {
        var own = Modify("OnIl", order: 1, index: 3) with { IndexBase = IndexBase.Modified };
        var session = await OpenAsync(Hook("OnEarlier"), own);
        _previews.OnPreview = (_, _, _, _, _) => ValueTask.FromResult(new PreviewedMethod(null, null, "The method could not be woven."));

        var editor = await ModifyEditorOfAsync(session, own);

        Assert.False(editor.Where.PreviousCommand.CanExecute(null));
        Assert.False(editor.Where.NextCommand.CanExecute(null));
        Assert.DoesNotContain("arrows", editor.Where.Note, StringComparison.Ordinal);
        Assert.Contains("The number counts the method with the earlier hooks applied", editor.Where.Note, StringComparison.Ordinal);
        Assert.EndsWith("Click the number to type it.", editor.Where.Note, StringComparison.Ordinal);
        Assert.False(session.CanUndo);
    });

    // ------------------------------------------------------------------------------------------------------------------------ the shell

    [Fact]
    public Task The_tabs_of_the_editor_ask_the_preview_service() => UiThread.RunAsync(async () =>
    {
        var own = Hook("OnOwn", order: 1);
        var session = await OpenAsync(Hook("OnEarlier"), own);
        using var shell = Shell(session);

        shell.OpenHookCommand.Execute(own.Id);
        var ofHook = Assert.IsType<SimpleHookEditorViewModel>(shell.SelectedTab!.Content).OriginalCode!;
        await WaitForAsync(() => ofHook.Preview is not null);
        shell.OpenMethodCommand.Execute(Heal);
        var ofMethod = Assert.IsType<MethodCodeViewModel>(shell.SelectedTab!.Content);
        await WaitForAsync(() => ofMethod.Preview is not null);

        Assert.Equal([own.Id, null], _previews.Requests.Select(request => request.Before));
    });

    private EditorViewModel Shell(ProjectSession session) =>
        new(session, _dialogs, new FakeFilePickerService(), new FakeWindowService(), _assemblies, new FakePatchRunner(), code: _code, previews: _previews);

    private async Task<ModifyHookEditorViewModel> ModifyEditorOfAsync(ProjectSession session, HookDefinition hook)
    {
        var shell = Shell(session);
        _disposables.Add(shell);
        var editor = new ModifyHookEditorViewModel(hook.Id, session, shell.ApplyEdit, _dialogs) { OriginalCode = ForHook(session, hook) };
        _disposables.Add(editor);
        await editor.OriginalCode!.LoadCommand.ExecuteAsync(null);

        return editor;
    }

    private async Task<SimpleHookEditorViewModel> EditorOfAsync(ProjectSession session, HookDefinition hook)
    {
        var shell = Shell(session);
        _disposables.Add(shell);
        var editor = new SimpleHookEditorViewModel(hook.Id, session, shell.ApplyEdit, _dialogs) { OriginalCode = ForHook(session, hook) };
        _disposables.Add(editor);
        await editor.OriginalCode!.LoadCommand.ExecuteAsync(null);

        return editor;
    }
}
