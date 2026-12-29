using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.ViewModels.Hooks;

/// <summary>
/// The editor of a Modify hook: where it is injected, how many original instructions it removes there, and the instructions it inserts.
/// <para>
/// Row edits are pending like fields. Adding, removing, moving and duplicating rows apply at once, in one edit with everything that is pending.
/// </para>
/// <para>
/// A branch operand of kind <see cref="OpType.Instruction"/> is an index into the inserted list or into the method's body. The row commands do not renumber it;
/// <see cref="BranchWarning"/> says so.
/// </para>
/// </summary>
public sealed partial class ModifyHookEditorViewModel : HookEditorViewModel
{
    private const string _branchWarning = "Branch operands refer to instruction indexes and were not renumbered";
    private const string _codeChanged = "The code changed; choose the instruction again.";
    private const string _notReplaced = "The instruction was not replaced";

    private readonly ProjectSession _session;
    private MethodCodeViewModel? _code;

    // The offer the question is about.
    private PickOffer? _asked;
    private int _removeCount;

    /// <summary>
    /// Creates the editor of the Modify hook <paramref name="id"/> and starts following <paramref name="session"/>.
    /// </summary>
    /// <param name="id">The hook to edit.</param>
    /// <param name="session">The open project.</param>
    /// <param name="applyEdit">Applies an edit to the project: <see cref="EditorViewModel.ApplyEdit"/>.</param>
    /// <param name="dialogs">Asks the questions of the conversion.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The project has no Modify hook <paramref name="id"/>.</exception>
    public ModifyHookEditorViewModel(HookId id, ProjectSession session, Func<string, Func<Project, Project>, bool> applyEdit, IDialogService dialogs)
        : base(id, session, applyEdit, dialogs, HookKind.Modify)
    {
        _session = session;
        Start();
    }

    /// <summary>
    /// How many original instructions the hook removes at its injection index; must not be negative.
    /// </summary>
    public int RemoveCount
    {
        get => _removeCount;
        set
        {
            if (SetField(ref _removeCount, value))
            {
                NumberChanged(nameof(RemoveCountText));
                IncreaseRemovedCommand.NotifyCanExecuteChanged();
                DecreaseRemovedCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>
    /// <see cref="RemoveCount"/> as the text of its box; text that is no whole number is kept (see <see cref="HookEditorViewModel.SetNumberText"/>).
    /// </summary>
    public string RemoveCountText
    {
        get => NumberText(RemoveCount);
        set => SetNumberText(value, number => RemoveCount = number);
    }

    /// <summary>
    /// The instructions the hook inserts, one row each. The collection is replaced row by row when the hook is reloaded or an instruction is added, removed, moved or duplicated.
    /// </summary>
    public ObservableCollection<InstructionRowViewModel> Instructions { get; } = [];

    /// <summary>
    /// A warning that does not stop anything: set after a structural edit when an instruction has a branch operand of kind <see cref="OpType.Instruction"/>, because those
    /// operands are instruction indexes and were not renumbered. Null otherwise, and after a reload.
    /// </summary>
    [ObservableProperty]
    public partial string? BranchWarning { get; private set; }

    /// <summary>
    /// What is asked before <see cref="ReplaceCommand"/> throws away instructions the user made, answered by <see cref="ConfirmReplaceCommand"/> or
    /// <see cref="KeepInstructionsCommand"/>; null when nothing is asked.
    /// </summary>
    [ObservableProperty]
    public partial string? ReplaceQuestion { get; private set; }

    /// <summary>
    /// What <see cref="ReplaceCommand"/> did, or why it did not; null after the next change.
    /// </summary>
    [ObservableProperty]
    public partial string? Message { get; private set; }

    private ModifyHook Current => (ModifyHook)Hook;

    /// <summary>
    /// Where the branch operand of <paramref name="row"/> lands, in words; null when the operand is no number of an instruction.
    /// </summary>
    internal string? HintFor(InstructionRowViewModel row)
    {
        if (row.OpType != OpType.Instruction || !int.TryParse(row.Operand, NumberStyles.Integer, CultureInfo.InvariantCulture, out var target))
        {
            return null;
        }

        if (row.ReferencesNewInstruction)
        {
            return target >= 0 && target < Instructions.Count
                ? string.Create(CultureInfo.InvariantCulture, $"→ instruction {target} of this hook")
                : string.Create(CultureInfo.InvariantCulture, $"→ instruction {target}: this hook has no such instruction");
        }

        // The operand counts the body as the hook finds it: the one with the earlier hooks, else the listed original only when no earlier hook changes it.
        var rows = _code?.RowsWithHooks ?? OriginalIl?.Rows ?? [];
        if (rows.IsEmpty || (_code?.RowsWithHooks is null && HookCodeMapper.WhyIndexHasNoPlace(Current with { IndexBase = IndexBase.Modified }, MethodHooks.On(_session, MethodKey.Of(Current))) is not null))
        {
            return string.Create(CultureInfo.InvariantCulture, $"→ #{target}");
        }

        return target >= 0 && target < rows.Length
            ? string.Create(CultureInfo.InvariantCulture, $"→ #{target} in the IL: {rows[target].OpCode} {rows[target].ShortOperand}").TrimEnd()
            : string.Create(CultureInfo.InvariantCulture, $"→ #{target}: the method has no such instruction");
    }

    /// <inheritdoc />
    protected override void OnOriginalCodeSet(MethodCodeViewModel? code)
    {
        _code = code;
        if (code is not null)
        {
            code.PlacementChanged += OnPlacementChanged;
            code.Replacer = this;
        }
    }

    /// <inheritdoc />
    protected override void OnHookTaken() => FollowPosition();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (_code is not null)
        {
            _code.PlacementChanged -= OnPlacementChanged;
            if (_code.Replacer == this)
            {
                _code.Replacer = null;
            }
        }

        base.Dispose(disposing);
    }

    private void OnPlacementChanged(object? sender, EventArgs e)
    {
        // The question names an instruction by its number, which is of the code it was asked in.
        if (_asked is { } asked && _code is not null && !_code.IsOfShownBody(asked))
        {
            KeepInstructions();
            Message = _codeChanged;
        }

        FollowPosition();
    }

    // The hints and the end of the remove count come from the listed instructions and from the hook's place in them.
    private void FollowPosition()
    {
        foreach (var row in Instructions)
        {
            row.RefreshHint();
        }

        IncreaseRemovedCommand.NotifyCanExecuteChanged();
        DecreaseRemovedCommand.NotifyCanExecuteChanged();
    }

    // The most instructions the engine removes there (the last one of a method stays); null when the hook's place in the method is not known.
    private int? MostRemoved()
    {
        if (_code?.RowsWithHooks is { } hooked)
        {
            return _code.RowWithHooks(Current) is { } row ? Math.Max(0, hooked.Length - row - 1) : null;
        }

        return OriginalIl is { InjectionIndex: { } index, Rows: var rows } && index == Current.InjectionIndex ? Math.Max(0, rows.Length - index - 1) : null;
    }

    private bool CanIncreaseRemoved() => CanEdit && (MostRemoved() is not { } most || RemoveCount < most);

    private bool CanDecreaseRemoved() => CanEdit && RemoveCount > 0;

    /// <summary>
    /// Removes one instruction more at the injection index, as one edit. Disabled where the method has none more to remove.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanIncreaseRemoved))]
    private void IncreaseRemoved()
    {
        if (CanIncreaseRemoved())
        {
            SetRemoved(RemoveCount + 1);
        }
    }

    /// <summary>
    /// Removes one instruction less, as one edit. Disabled at 0.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDecreaseRemoved))]
    private void DecreaseRemoved()
    {
        if (CanDecreaseRemoved())
        {
            SetRemoved(RemoveCount - 1);
        }
    }

    private void SetRemoved(int count) =>
        ApplyFieldEdit(
            "Edit " + Hook.HookName,
            project => HookEdits.UpdateModify(project, Id, hook => hook with { RemoveCount = count }),
            hook => RemoveCount = ((ModifyHook)hook).RemoveCount);

    /// <inheritdoc />
    protected override void CollectErrors(List<string> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);

        if (RemoveCount != Current.RemoveCount && RemoveCount < 0)
        {
            errors.Add("The remove count must not be negative.");
        }

        foreach (var row in Instructions)
        {
            if (row.Error is { } error)
            {
                errors.Add($"Instruction {row.Index}: {error}");
            }
        }
    }

    /// <inheritdoc />
    protected override bool HasPendingChanges() =>
        HasPendingCommonChanges()
        || RemoveCount != Current.RemoveCount
        || Instructions.Any(static row => row.IsPending);

    /// <inheritdoc />
    protected override Func<Project, Project> CreateEdit() => CreateEdit([.. Instructions.Select(static row => row.ToInstruction())]);

    /// <inheritdoc />
    protected override void LoadFields(HookDefinition hook)
    {
        var modify = (ModifyHook)hook;
        RemoveCount = modify.RemoveCount;
        LoadRows(modify.Instructions);
        BranchWarning = null;
        KeepInstructions();
        Message = null;
    }

    /// <inheritdoc />
    protected override void AcceptCommitted(HookDefinition hook)
    {
        var instructions = ((ModifyHook)hook).Instructions;
        if (instructions.Length != Instructions.Count)
        {
            LoadRows(instructions);

            return;
        }

        for (var i = 0; i < instructions.Length; i++)
        {
            Instructions[i].Original = instructions[i];
        }
    }

    /// <inheritdoc />
    protected override async Task ConvertCoreAsync()
    {
        var dialog = new ConvertDialogViewModel(Hook.HookName);
        if (!await PromptConvertAsync(dialog) || !dialog.CanAccept || !CanEdit)
        {
            return;
        }

        var (returns, arguments, text) = (dialog.ReturnBehavior, dialog.ArgumentBehavior, dialog.ArgumentString);
        var argumentString = string.IsNullOrEmpty(text) ? null : text;
        ApplyEdit($"Convert {Hook.HookName} to a Simple hook", project => HookEdits.ConvertToSimple(project, Id, returns, arguments, argumentString), reload: false);
    }

    /// <inheritdoc />
    protected override void OnEditabilityChanged()
    {
        AddBelowCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
        DuplicateCommand.NotifyCanExecuteChanged();
        IncreaseRemovedCommand.NotifyCanExecuteChanged();
        DecreaseRemovedCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// A row was edited: the pending fields are checked again.
    /// </summary>
    internal void RowEdited()
    {
        KeepInstructions();
        Message = null;
        Revalidate();
    }

    private bool CanEditRows() => CanEdit;

    /// <summary>
    /// Inserts a new <c>nop</c> row below <paramref name="row"/>, or at the end of the list when there is no row (an empty list included).
    /// </summary>
    /// <param name="row">The row to insert below; may be null.</param>
    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void AddBelow(InstructionRowViewModel? row) =>
        Restructure("Add an instruction to", row, requireRow: false, static (list, index) =>
        {
            list.Insert(index < 0 ? list.Count : index + 1, HookEdits.NewInstruction("nop", OpType.None, null));

            return true;
        });

    /// <summary>
    /// Removes <paramref name="row"/>.
    /// </summary>
    /// <param name="row">The row to remove.</param>
    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void Remove(InstructionRowViewModel? row) =>
        Restructure("Remove an instruction from", row, requireRow: true, static (list, index) =>
        {
            list.RemoveAt(index);

            return true;
        });

    /// <summary>
    /// Moves <paramref name="row"/> one place up; the first row stays where it is.
    /// </summary>
    /// <param name="row">The row to move.</param>
    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void MoveUp(InstructionRowViewModel? row) =>
        Restructure("Move an instruction in", row, requireRow: true, static (list, index) => Swap(list, index, index - 1));

    /// <summary>
    /// Moves <paramref name="row"/> one place down; the last row stays where it is.
    /// </summary>
    /// <param name="row">The row to move.</param>
    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void MoveDown(InstructionRowViewModel? row) =>
        Restructure("Move an instruction in", row, requireRow: true, static (list, index) => Swap(list, index, index + 1));

    /// <summary>
    /// Inserts a copy of <paramref name="row"/> below it.
    /// </summary>
    /// <param name="row">The row to copy.</param>
    [RelayCommand(CanExecute = nameof(CanEditRows))]
    private void Duplicate(InstructionRowViewModel? row) =>
        Restructure("Duplicate an instruction of", row, requireRow: true, static (list, index) =>
        {
            list.Insert(index + 1, list[index] with { });

            return true;
        });

    private static bool Swap(List<InstructionData> list, int from, int to)
    {
        if (to < 0 || to >= list.Count)
        {
            return false;
        }

        (list[from], list[to]) = (list[to], list[from]);

        return true;
    }

    /// <summary>
    /// Applies one structural change together with everything that is pending, as one edit, and reloads the rows from the project. Does nothing when the editor is
    /// read-only, the row is not one of this editor's, a pending value is invalid, or <paramref name="change"/> says there is nothing to change.
    /// </summary>
    private void Restructure(string what, InstructionRowViewModel? row, bool requireRow, Func<List<InstructionData>, int, bool> change)
    {
        if (!CanEdit)
        {
            return;
        }

        var index = -1;
        if (row is not null)
        {
            index = Instructions.IndexOf(row);
        }

        if ((row is null && requireRow) || (row is not null && index < 0))
        {
            return;
        }

        Revalidate();
        if (HasErrors)
        {
            return;
        }

        var list = Instructions.Select(static r => r.ToInstruction()).ToList();
        if (!change(list, index))
        {
            return;
        }

        var hasBranch = list.Any(static instruction => instruction.OpType == OpType.Instruction);
        if (ApplyEdit($"{what} {Hook.HookName}", CreateEdit([.. list]), reload: true) && !IsDetached)
        {
            BranchWarning = hasBranch ? _branchWarning : null;
        }
    }

    private bool CanReplace(PickOffer? offer) => CanEdit && offer is { IsAvailable: true };

    /// <summary>
    /// Moves the hook to the offered instruction (<see cref="MethodCodeViewModel.ReplaceOffer"/>), has it remove that one instruction and insert a copy of it, as one
    /// edit with everything that is pending. Where that would throw away instructions the user made it asks first (<see cref="ReplaceQuestion"/>): an empty list and a copy
    /// nobody has touched are replaced at once. Where nothing is changed, an offer of code that is not the one shown any more included, <see cref="Message"/> says why.
    /// Invalid values in what is replaced, the instructions, the place and the remove count, do not stand in the way.
    /// </summary>
    /// <param name="offer">The offer.</param>
    /// <returns>A task that completes when the instruction was replaced, or the question asked.</returns>
    [RelayCommand(CanExecute = nameof(CanReplace))]
    private async Task ReplaceAsync(PickOffer? offer)
    {
        if (!CanReplace(offer))
        {
            return;
        }

        if (await WhyNoLongerAsync(offer!) is { } why)
        {
            Message = why;

            return;
        }

        // Asked again about another row the question opens anew, and takes the focus again.
        KeepInstructions();
        Message = null;
        if (HasInstructionsOfTheUser())
        {
            _asked = offer;
            var instructions = Instructions.Count == 1 ? "the instruction" : string.Create(CultureInfo.InvariantCulture, $"the {Instructions.Count} instructions");
            ReplaceQuestion = string.Create(CultureInfo.InvariantCulture, $"Replace {instructions} in this hook with a copy of #{offer!.Row}? The hook then removes that instruction and inserts the copy.");

            return;
        }

        Replace(offer!.Row!.Value);
    }

    /// <summary>
    /// Answers <see cref="ReplaceQuestion"/> with no: the instructions stay.
    /// </summary>
    [RelayCommand]
    private void KeepInstructions()
    {
        _asked = null;
        ReplaceQuestion = null;
    }

    /// <summary>
    /// Answers <see cref="ReplaceQuestion"/> with yes.
    /// </summary>
    /// <returns>A task that completes when the instruction was replaced.</returns>
    [RelayCommand]
    private async Task ConfirmReplaceAsync()
    {
        if (_asked is not { Row: { } row } asked)
        {
            return;
        }

        KeepInstructions();
        if (await WhyNoLongerAsync(asked) is { } why)
        {
            Message = why;

            return;
        }

        Replace(row);
    }

    // Why the row of an offer no longer means what it did, or nothing can be changed any more; null when neither. The game files are looked at as before a pick.
    private async Task<string?> WhyNoLongerAsync(PickOffer offer)
    {
        if (_code is not { } code || !code.IsOfShownBody(offer) || (code.HaveGameFilesChangedAsync is { } haveChanged && await haveChanged()))
        {
            return _codeChanged;
        }

        // The project may have changed too while the files were looked at.
        if (!CanEdit)
        {
            return _notReplaced + ": the hook cannot be edited now.";
        }

        return code.IsOfShownBody(offer) ? null : _codeChanged;
    }

    // Instructions that a replacement would lose: any but none at all and the untouched copy of the one instruction the hook replaces.
    private bool HasInstructionsOfTheUser() =>
        Instructions.Count > 0
        && !(Instructions is [{ IsPending: false } only] && RemoveCount == 1 && _code?.CopyAt(Current) is { } copy && InstructionCopy.AreSame(only.Original, copy));

    private void Replace(int row)
    {
        // Of the fields that are checked, only the name stays: the instructions, the place and the remove count are written anew.
        if (IsHookNameEmptied)
        {
            Message = _notReplaced + ": the hook name must not be empty.";

            return;
        }

        if (_code is not { } code)
        {
            Message = _codeChanged;

            return;
        }

        var offer = code.OfferToReplace(row);
        if (offer is not { IsAvailable: true, Place: { } place, Copy: { } copy })
        {
            Message = offer.Reason;

            return;
        }

        var inIl = code.Il.KeepsScroll;
        code.Il.KeepsScroll = true;
        try
        {
            if (!ApplyEdit($"Replace an instruction in {Hook.HookName}", CreateEdit([copy], place.Index, place.Base, removeCount: 1), reload: true))
            {
                Message = _notReplaced + ": the project could not be changed.";
            }
            else if (!IsDetached)
            {
                Message = $"Replacing {copy.OpCode}. Edit the copy under Instructions inserted.";
            }
        }
        finally
        {
            code.Il.KeepsScroll = inIl;
        }
    }

    private Func<Project, Project> CreateEdit(ImmutableArray<InstructionData> instructions) => CreateEdit(instructions, InjectionIndex, IndexBase, RemoveCount);

    private Func<Project, Project> CreateEdit(ImmutableArray<InstructionData> instructions, int index, IndexBase indexBase, int removeCount)
    {
        // Captured now: the pending values at the time of the commit.
        var (hookName, description, category, disabled) = (HookName, Description, Category, Disabled);

        return project => HookEdits.UpdateModify(project, Id, hook => hook with
        {
            HookName = hookName,
            Description = MergeText(description, hook.Description),
            Category = CategoryToStore(category, hook.Category),
            Disabled = disabled,
            InjectionIndex = index,
            IndexBase = indexBase,
            RemoveCount = removeCount,
            Instructions = instructions,
        });
    }

    private void LoadRows(ImmutableArray<InstructionData> instructions)
    {
        Instructions.Clear();
        for (var i = 0; i < instructions.Length; i++)
        {
            Instructions.Add(new InstructionRowViewModel(instructions[i], i, this));
        }
    }
}
