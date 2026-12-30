using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.ViewModels.Hooks;

/// <summary>
/// "Where" of a hook editor: the position of the hook in its method, the arrows that move it and a sentence about it. It shows the hook as it is in the project;
/// what a place is stored as follows <see cref="HookPositions"/>.
/// <para>
/// By line (<see cref="ShowsLine"/>: Simple and Initialize Oxide hooks) the arrows go from one statement that takes a hook to the next, and a Simple hook can be before
/// or after the line (<see cref="Side"/>).
/// </para>
/// <para>
/// By number (<see cref="IsNumbered"/>: IL hooks, and the others where no line can be chosen) the index can be typed and the arrows move one instruction.
/// </para>
/// </summary>
/// <remarks>Not thread-safe: used from the UI thread.</remarks>
public sealed partial class WhereViewModel : ObservableObject
{
    private const string _noCode = "The method's code is not there.";
    private const string _noLine = "no line";
    private const string _countsEarlierHooks = "The number counts the method with the earlier hooks applied, which the code shown does not include yet.";
    private const string _countsTheHooks = "The number counts the method with the earlier hooks applied.";
    private const string _countsTheGame = "The number counts the untouched game method.";
    private const string _byLineHint = "Use the arrows, or Move hook here on a code line or IL row.";
    private const string _byPickHint = "Use the arrows, click the number to type it, or Move hook here on a code line or IL row.";
    private const string _byNumberHint = "Use the arrows, or click the number to type it.";
    private const string _byArrowsHint = "Use the arrows.";
    private const string _byTypingHint = "Click the number to type it.";

    private readonly ProjectSession _session;
    private readonly HookId _id;
    private readonly HookKind _kind;
    private readonly Func<bool> _canEdit;
    private readonly Func<NewHookPlace, bool> _move;
    private readonly Func<bool> _isIndexWrong;

    // For each index the user put the hook "after" a line with: the statement of that line (where its IL starts).
    private readonly Dictionary<int, int> _after = [];

    private MethodCodeViewModel? _code;

    // Where the arrows and the two sides go; null where there is nothing.
    private Place? _previous;
    private Place? _next;
    private Place? _insertBefore;
    private Place? _insertAfter;

    private InsertSide? _side;
    // What the code pane was told to select last, so that it is told only when the hook's line changes: what the user looks at stays otherwise.
    private (DecompiledMethod Code, int Line)? _selected;

    internal WhereViewModel(ProjectSession session, HookId id, HookKind kind, Func<bool> canEdit, Func<NewHookPlace, bool> move, Func<bool> isIndexWrong)
    {
        _session = session;
        _id = id;
        _kind = kind;
        _canEdit = canEdit;
        _move = move;
        _isIndexWrong = isIndexWrong;
        PositionText = _noLine;
    }

    /// <summary>
    /// Whether the position is shown and moved by line.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNumbered))]
    [NotifyPropertyChangedFor(nameof(HasSideChoice))]
    [NotifyPropertyChangedFor(nameof(TargetName))]
    [NotifyPropertyChangedFor(nameof(PreviousName))]
    [NotifyPropertyChangedFor(nameof(NextName))]
    [NotifyPropertyChangedFor(nameof(PreviousToolTip))]
    [NotifyPropertyChangedFor(nameof(NextToolTip))]
    public partial bool ShowsLine { get; private set; }

    /// <summary>
    /// Whether the position is shown and moved by the number of its instruction.
    /// </summary>
    public bool IsNumbered => !ShowsLine;

    /// <summary>
    /// By line <c>line 4</c>, or "no line" when the hook has none; by number <c>#7</c>; "the whole method" for C# code that replaces it.
    /// </summary>
    [ObservableProperty]
    public partial string PositionText { get; private set; }

    /// <summary>
    /// By line the text of the statement on that line, without its indentation; empty when there is none. By number the opcode and the short operand of the instruction, or why it cannot be shown.
    /// </summary>
    [ObservableProperty]
    public partial string TargetText { get; private set; } = string.Empty;

    /// <summary>
    /// Whether <see cref="TargetText"/> is code; false when it says why no instruction can be shown.
    /// </summary>
    [ObservableProperty]
    public partial bool IsTargetCode { get; private set; } = true;

    /// <summary>
    /// The instruction with its operand in full; null when <see cref="TargetText"/> shows no instruction.
    /// </summary>
    [ObservableProperty]
    public partial string? TargetToolTip { get; private set; }

    /// <summary>
    /// What <see cref="TargetText"/> is, for a screen reader.
    /// </summary>
    public string TargetName => ShowsLine ? "Target statement" : "Target instruction";

    /// <summary>
    /// The name of the arrow that goes back.
    /// </summary>
    public string PreviousName => ShowsLine ? "Previous statement" : "Previous instruction";

    /// <summary>
    /// The name of the arrow that goes on.
    /// </summary>
    public string NextName => ShowsLine ? "Next statement" : "Next instruction";

    /// <summary>
    /// What the arrow that goes back does.
    /// </summary>
    public string PreviousToolTip => ShowsLine ? "Move the hook to the statement before" : "Move the hook one instruction back";

    /// <summary>
    /// What the arrow that goes on does.
    /// </summary>
    public string NextToolTip => ShowsLine ? "Move the hook to the next statement" : "Move the hook one instruction on";

    /// <summary>
    /// Where exactly the hook runs, or why that cannot be shown.
    /// </summary>
    [ObservableProperty]
    public partial string Note { get; private set; } = _noCode;

    /// <summary>
    /// Whether the choice between before and after the line is offered: a Simple hook shown by line.
    /// </summary>
    public bool HasSideChoice => ShowsLine && _kind == HookKind.Simple;

    /// <summary>
    /// The side of the line the hook is on; null in the middle of a statement and where there is no line. Setting it moves the hook there as one edit; a side that is not offered
    /// (<see cref="CanInsertBefore"/>, <see cref="CanInsertAfter"/>) and null change nothing.
    /// </summary>
    public InsertSide? Side
    {
        get => _side;
        set
        {
            // A list that shows the side may hand it back, or nothing while it changes hands.
            if (value is not { } side || side == _side)
            {
                return;
            }

            if (_canEdit() && (side == InsertSide.After ? _insertAfter : _insertBefore) is { } place)
            {
                MoveTo(place);
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Whether the hook can go right before the statement on its line.
    /// </summary>
    [ObservableProperty]
    public partial bool CanInsertBefore { get; private set; }

    /// <summary>
    /// Whether the hook can go right after the statement on its line.
    /// </summary>
    [ObservableProperty]
    public partial bool CanInsertAfter { get; private set; }

    /// <summary>
    /// What choosing "before" does, or why it is not offered.
    /// </summary>
    [ObservableProperty]
    public partial string? InsertBeforeHelp { get; private set; }

    /// <summary>
    /// What choosing "after" does, or why it is not offered.
    /// </summary>
    [ObservableProperty]
    public partial string? InsertAfterHelp { get; private set; }

    /// <summary>
    /// Whether the hook can be changed at all.
    /// </summary>
    internal bool CanMove => _canEdit();

    /// <summary>
    /// Takes the code of the hook's method, which says where the hook is; null when there is none.
    /// </summary>
    internal void Follow(MethodCodeViewModel? code)
    {
        if (_code is not null)
        {
            _code.PlacementChanged -= OnPlacementChanged;
            _code.Mover = null;
        }

        _code = code;
        if (code is not null)
        {
            code.PlacementChanged += OnPlacementChanged;
            code.Mover = this;
        }

        Refresh();
    }

    /// <summary>
    /// Reads the position of the hook again.
    /// </summary>
    internal void Refresh()
    {
        _previous = _next = _insertBefore = _insertAfter = null;
        var hook = HookEdits.Find(_session.Project, _id)?.Hook;
        // Whether the hook's number counts earlier hooks that the code shown does not have, all of them or one.
        var earlier = hook is not null && (_code?.RowsWithHooks is null ? CountsEarlierHooks(hook) : _code.LacksEarlierHooks && BaseOf(hook) == IndexBase.Modified);
        if (hook is not (null or ModifyHook or CSharpHook { Mode: not CSharpHookMode.Insert }) && _code is { IsPlaced: true, Decompiled: { NoMapReason: null, Statements.IsEmpty: false } code } && !_isIndexWrong() && !earlier)
        {
            ShowStatement(hook, code);
        }
        else
        {
            ShowNumber(hook, earlier);
        }

        OnPropertyChanged(nameof(Side));
        PreviousCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();

        // The offers of the pane say where the hook is, and on which side of a line it goes.
        _code?.UpdateOffers();
    }

    private void ShowStatement(HookDefinition hook, DecompiledMethod code)
    {
        var pane = _code!;

        // An instruction of the body that is shown; -1 where the hook's is not in it.
        var index = pane.ShownIndexOf(hook).Index ?? -1;
        var stops = StopsOf(code, pane.Il.Instructions);
        var after = _kind == HookKind.Simple ? AfterStatementAt(code, stops, index) : null;
        var line = after?.StartLine ?? pane.InjectionLine;
        var statement = after ?? (line is { } at ? code.StatementAtLine(at) : null);
        var reason = after is null ? pane.InjectionNote : null;
        InsertSide? side = after is not null ? InsertSide.After : line is not null && reason is null ? InsertSide.Before : null;
        int? entry = stops.Where(stop => stop.Line == line).Select(static stop => (int?)stop.Index).FirstOrDefault();

        _side = side;
        _insertBefore = side == InsertSide.Before ? new Place(index) : entry is { } start ? new Place(start) : null;
        _insertAfter = side == InsertSide.After ? new Place(index, after!.IlStart) : statement?.AfterInstruction is { } end ? new Place(end, statement.IlStart) : null;

        ShowsLine = true;
        PositionText = line is null ? _noLine : string.Create(CultureInfo.InvariantCulture, $"line {line}");
        var lines = code.Text.Split('\n');
        TargetText = line is { } shown && shown >= 1 && shown <= lines.Length ? lines[shown - 1].Trim() : string.Empty;
        IsTargetCode = true;
        TargetToolTip = null;

        var number = pane.NumbersOf(hook) ?? string.Create(CultureInfo.InvariantCulture, $"#{index}");
        var sentence = (side, line, reason) switch
        {
            (InsertSide.After, _, _) => $"After this statement, at IL {number}.",
            // Drawn in the code without a line of its own: there is nothing wrong to tell.
            (_, null, _) when pane.IsDrawnWithoutLine => $"At IL {number}.",
            (_, null, _) => pane.WhyNoLine,
            (_, _, null) => $"Before this statement, at IL {number}.",
            _ when IsPastEntry(code, index) => string.Create(CultureInfo.InvariantCulture, $"At IL {number}, in the middle of line {line}."),
            _ => $"{reason} At IL {number}.",
        };
        var noAfter = _kind == HookKind.Simple && side == InsertSide.Before ? statement?.NoAfterReason : null;
        var canEdit = _canEdit() && !pane.IsReading;
        Note = Sentences(sentence, noAfter, !canEdit ? null : pane.HasPickButton ? _byLineHint : _byArrowsHint);

        var refusedBefore = Refusal(hook, _insertBefore);
        if (refusedBefore is not null)
        {
            _insertBefore = null;
        }

        var refusedAfter = Refusal(hook, _insertAfter);
        if (refusedAfter is not null)
        {
            _insertAfter = null;
        }

        CanInsertBefore = canEdit && _insertBefore is not null;
        CanInsertAfter = canEdit && _insertAfter is not null;
        InsertBeforeHelp = _insertBefore is not null ? "Run the hook right before the statement on this line." : refusedBefore ?? statement?.NoEntryReason ?? pane.WhyNoLine;
        InsertAfterHelp = _insertAfter is not null ? "Run the hook right after the statement on this line." : refusedAfter ?? statement?.NoAfterReason ?? pane.WhyNoLine;

        if (canEdit)
        {
            FindNeighbours(code, [.. stops.Where(stop => CanStore(hook, new Place(stop.Index)) && pane.WhyInside(stop.Index) is null)], line, after is null ? index : entry ?? after.InstructionStart, index);
        }

        if (line is { } chosen && _selected != (code, chosen))
        {
            // Code that was read again with the hook on the same line leaves the line the user has selected.
            var moved = _selected?.Line != chosen || pane.SelectedLine == 0;
            _selected = (code, chosen);
            if (moved && pane.SelectedLine != chosen)
            {
                pane.SelectLineCommand.Execute(chosen);
            }
        }
    }

    private void ShowNumber(HookDefinition? hook, bool earlier)
    {
        _side = null;
        _selected = null;
        ShowsLine = false;

        CanInsertBefore = CanInsertAfter = false;
        InsertBeforeHelp = InsertAfterHelp = null;
        if (hook is null)
        {
            PositionText = string.Empty;
            TargetText = string.Empty;
            TargetToolTip = null;
            Note = string.Empty;

            return;
        }

        // The number, the instruction and the arrows are those of the body that is shown.
        var shown = _code is null ? IndexOf(hook) : _code.ShownIndexOf(hook).Index;
        var count = _code?.Il.Rows.Length ?? 0;
        var isWhole = hook is CSharpHook { Mode: CSharpHookMode.ReplaceBody };
        var canEdit = _canEdit() && _code?.IsReading != true && !isWhole;
        PositionText = string.Create(CultureInfo.InvariantCulture, $"#{NumberOf(hook)}");

        // One instruction at a time, and never further out of the instructions that are known to be there: those of the body that is shown. An index that counts earlier hooks' instructions
        // can properly be past them. Without them no number is known to be in range.
        // While anything is still being read there are no arrows, as there are no picks. A hook that is shown by line is about to be: an arrow would step one instruction instead of one statement.
        var isComing = _code is { IsBeingRead: true };
        if (canEdit && count > 0 && !isComing && shown is { } at)
        {
            _previous = Step(hook, at, -1, count);
            _next = at >= -1 ? Step(hook, at, 1, count) : null;
        }

        var hint = !canEdit ? null
            : _previous is null && _next is null && !isComing ? _byTypingHint
            : _kind == HookKind.Modify && _code is { HasPickButton: true } pane && pane.OffersPicks(BaseOf(hook)) ? _byPickHint
            : _byNumberHint;

        // Where the body it counts is not on show, or has the hook at no instruction, what the number counts has to be said.
        var counts = earlier ? _countsEarlierHooks
            : _code is not null && shown is null ? BaseOf(hook) == IndexBase.Original ? _countsTheGame : _countsTheHooks
            : _code?.RowsWithHooks is null && BaseOf(hook) == IndexBase.Original && _code?.EarlierHooksChangeBody() == true ? _countsTheGame : null;

        if (isWhole)
        {
            PositionText = "the whole method";
            IsTargetCode = false;
            TargetText = string.Empty;
            TargetToolTip = null;
            Note = "The code of this hook replaces the whole method.";

            return;
        }

        // The IL viewer marks an instruction only for an index that has a place in the original body; without that mark nothing is shown as the hook's instruction.
        if (_code is { Il: { InjectionIndex: { } marked, Rows: var rows } } && marked < rows.Length && shown == marked)
        {
            var row = rows[marked];
            IsTargetCode = true;
            TargetText = $"{row.OpCode} {row.ShortOperand}".TrimEnd();
            TargetToolTip = $"{row.OpCode} {row.Operand}".TrimEnd();
            Note = Sentences(DescribeInstruction(marked, RemovedBy(hook), counts is null ? _code.NumbersOf(hook) : null), counts, hint);
        }
        else
        {
            IsTargetCode = false;
            TargetText = _code?.WhyNoLine ?? _noCode;
            TargetToolTip = null;
            Note = Sentences(counts, hint);
        }
    }

    // The nearest instruction in one direction the hook can be stored at: one that cannot be (an earlier hook removes it) is stepped over.
    private Place? Step(HookDefinition hook, int from, int direction, int count)
    {
        var to = from + direction;

        // Back from a number far past the body, where that number itself cannot be kept, starts at the last instruction.
        if (direction < 0 && to >= count && !CanStore(hook, new Place(to)))
        {
            to = count - 1;
        }

        for (; to >= 0 && (direction < 0 || to < count); to += direction)
        {
            if (CanStore(hook, new Place(to)))
            {
                return new Place(to);
            }
        }

        return null;
    }

    private bool CountsEarlierHooks(HookDefinition hook) =>
        hook is SimpleHook { IndexBase: IndexBase.Modified } or ModifyHook { IndexBase: IndexBase.Modified } or InitOxideHook { IndexBase: IndexBase.Modified } or CSharpHook
        && HookCodeMapper.WhyIndexHasNoPlace(hook, MethodHooks.On(_session, MethodKey.Of(hook))) is not null;

    // Whether a place of the body that is shown has an index to be stored as.
    private bool CanStore(HookDefinition hook, Place? place) => place is { } found && _code?.PlaceOf(found.Index, BaseOf(hook)).Place is not null;

    // Why a place of the body that is shown has none; null for one that has, and where there is no place.
    private string? Refusal(HookDefinition hook, Place? place) =>
        place is { } found ? _code?.WhyInside(found.Index) ?? _code?.PlaceOf(found.Index, BaseOf(hook)).Reason : null;

    /// <summary>
    /// The number that is shown for a hook: of the instruction of the shown body it is at, or the one that is stored where it is at none.
    /// </summary>
    internal int NumberOf(HookDefinition hook) => _code?.ShownIndexOf(hook).Index ?? IndexOf(hook);

    private string DescribeInstruction(int index, int removed, string? numbers)
    {
        var what = removed switch
        {
            <= 0 => "Before this instruction",
            1 => "Replaces this instruction",
            _ => string.Create(CultureInfo.InvariantCulture, $"Replaces {removed} instructions from this one"),
        };
        var at = numbers is null ? string.Empty : ", at IL " + numbers;
        if (_code!.InjectionLine is not { } line)
        {
            return _code.IsDrawnWithoutLine ? $"{what}{at}." : $"{what}{at}. {_code.WhyNoLine}";
        }

        if (_code.InjectionNote is not { } reason)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{what}, at the start of line {line}{at}.");
        }

        // A note is also there for a statement that takes no hook and for a position in front of a statement's own code. Only past the statement's entry is the position its middle.
        return _code.Decompiled is { } code && IsPastEntry(code, index)
            ? string.Create(CultureInfo.InvariantCulture, $"{what}, in the middle of line {line}{at}.")
            : string.Create(CultureInfo.InvariantCulture, $"{what}, on line {line}{at}. {reason}");
    }

    private static bool IsPastEntry(DecompiledMethod code, int index) => code.MapInstruction(index).Statement?.EntryInstruction is { } entry && index > entry;

    private static string Sentences(params ReadOnlySpan<string?> sentences) => string.Join(' ', sentences.ToArray().OfType<string>());

    private static int RemovedBy(HookDefinition hook) => hook switch
    {
        ModifyHook modify => modify.RemoveCount,
        CSharpHook { Mode: CSharpHookMode.Replace } csharp => csharp.ReplaceCount,
        _ => 0,
    };

    internal static int IndexOf(HookDefinition hook) => hook switch
    {
        SimpleHook simple => simple.InjectionIndex,
        ModifyHook modify => modify.InjectionIndex,
        InitOxideHook initialize => initialize.InjectionIndex,
        CSharpHook csharp => csharp.InjectionIndex,
        _ => 0,
    };

    /// <summary>
    /// What a hook's index counts.
    /// </summary>
    internal static IndexBase BaseOf(HookDefinition hook) => hook switch
    {
        SimpleHook simple => simple.IndexBase,
        ModifyHook modify => modify.IndexBase,
        InitOxideHook initialize => initialize.IndexBase,
        _ => IndexBase.Modified,
    };

    // The lines a hook can go in front of, in the order of the lines, each with its instruction. Only a line whose instruction is shown on that line again: otherwise an arrow would lead away from it.
    private static List<(int Line, int Index)> StopsOf(DecompiledMethod code, System.Collections.Immutable.ImmutableArray<ListedInstruction> il)
    {
        var stops = new List<(int, int)>();
        for (var line = 1; line <= code.LineCount; line++)
        {
            if (HookCodeMapper.InstructionIndexForLine(code, il, line) is { } entry && code.MapAnchor(il[entry].Offset).Statement?.StartLine == line)
            {
                stops.Add((line, entry));
            }
        }

        return stops;
    }

    // The statement the hook is shown after: the one the user chose "after" for, or else one whose end the index is while no line starts there.
    private StatementSpan? AfterStatementAt(DecompiledMethod code, List<(int Line, int Index)> stops, int index)
    {
        if (_after.TryGetValue(index, out var chosen) && code.Statements.FirstOrDefault(s => s.IlStart == chosen && s.AfterInstruction == index) is { } statement)
        {
            return statement;
        }

        return stops.Any(stop => stop.Index == index) ? null : code.Statements.FirstOrDefault(s => s.AfterInstruction == index);
    }

    // The statement in front of the hook's own place and the one behind it: a hook in the middle of a statement goes back to its start first. Without a line the order of the IL says which.
    private void FindNeighbours(DecompiledMethod code, List<(int Line, int Index)> stops, int? line, int own, int index)
    {
        (int Line, int Index)? previous = null;
        (int Line, int Index)? next = null;
        if (line is { } at)
        {
            foreach (var stop in stops.Where(stop => stop.Index != own))
            {
                if (stop.Line < at || (stop.Line == at && stop.Index < own))
                {
                    previous = stop;
                }
                else
                {
                    next = stop;
                    break;
                }
            }
        }
        else
        {
            foreach (var stop in stops.OrderBy(static stop => stop.Index))
            {
                if (stop.Index < index)
                {
                    previous = stop;
                }
                else if (stop.Index > index)
                {
                    next = stop;
                    break;
                }
            }
        }

        _previous = previous is { } back ? PlaceAt(code, back) : null;
        _next = next is { } on ? PlaceAt(code, on) : null;
    }

    // An arrow keeps the side where the line it goes to offers it.
    private Place PlaceAt(DecompiledMethod code, (int Line, int Index) stop) =>
        _side == InsertSide.After && code.StatementAtLine(stop.Line) is { AfterInstruction: { } after } statement ? new Place(after, statement.IlStart) : new Place(stop.Index);

    private void MoveTo(Place place)
    {
        if (place.After is { } statement)
        {
            _after[place.Index] = statement;
        }
        else
        {
            _ = _after.Remove(place.Index);
        }

        if (HookEdits.Find(_session.Project, _id)?.Hook is { } hook && _code is { } pane && pane.PlaceOf(place.Index, BaseOf(hook)).Place is { } to)
        {
            _ = _move(to);
        }

        // A move to the index the hook has is no edit; the side may still be another one.
        Refresh();
    }

    private void OnPlacementChanged(object? sender, EventArgs e) => Refresh();

    /// <summary>
    /// Moves the hook to an instruction of the shown body, as one edit.
    /// </summary>
    /// <param name="index">The instruction.</param>
    /// <param name="after">The statement (where its IL starts) the hook then runs after; null for one that runs before what follows.</param>
    internal void MoveTo(int index, int? after) => MoveTo(new Place(index, after));

    private bool CanGoBack() => _previous is not null && _canEdit();

    private bool CanGoOn() => _next is not null && _canEdit();

    /// <summary>
    /// Moves the hook one statement or, by number, one instruction back. Disabled at the first one and while the hook cannot be changed.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void Previous()
    {
        if (CanGoBack() && _previous is { } place)
        {
            MoveTo(place);
        }
    }

    /// <summary>
    /// Moves the hook one statement or, by number, one instruction on. Disabled at the last one and while the hook cannot be changed.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanGoOn))]
    private void Next()
    {
        if (CanGoOn() && _next is { } place)
        {
            MoveTo(place);
        }
    }

    // A position the hook can be moved to; After is the statement (where its IL starts) the position is "after", null for "before".
    private readonly record struct Place(int Index, int? After = null);
}
