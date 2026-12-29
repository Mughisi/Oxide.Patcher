using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.ViewModels.Hooks;

/// <summary>
/// One instruction of a Modify hook in the editor: the opcode, what the operand is, the operand as text and whether it refers to another inserted instruction.
/// The values are <em>pending</em> until the editor commits them (see <see cref="HookEditorViewModel"/>): an opcode that is not in
/// <see cref="HookEdits.KnownOpCodes"/> is shown in <see cref="Error"/> and never applied. The setters ignore their input while the editor is read-only.
/// <para>
/// The operand is edited as text. When it is applied it takes the shape the file reader gives it (see <see cref="HookEdits.NewInstruction(string, OpType, string?)"/>): for the
/// <see cref="OpType.Instruction"/>, <see cref="OpType.Variable"/> and <see cref="OpType.Parameter"/> kinds a number when the text is one. A row that was not edited keeps
/// its original instruction as it is.
/// </para>
/// </summary>
/// <remarks>Rows are created by <see cref="ModifyHookEditorViewModel"/> only; a row belongs to one load of the hook (a reload makes new rows).</remarks>
public sealed class InstructionRowViewModel : ObservableObject
{
    private readonly ModifyHookEditorViewModel _owner;
    private string _opCode;
    private OpType _opType;
    private string? _operand;
    private bool _referencesNewInstruction;
    private int _index;

    internal InstructionRowViewModel(InstructionData original, int index, ModifyHookEditorViewModel owner)
    {
        Original = original;
        _owner = owner;
        _index = index;
        _opCode = original.OpCode;
        _opType = original.OpType;
        _operand = OperandText(original);
        _referencesNewInstruction = original.ReferencesNewInstruction;
    }

    /// <summary>
    /// The position of the row in the instruction list, counted from 0: the number a branch operand of kind <see cref="OpType.Instruction"/> refers to.
    /// </summary>
    public int Index
    {
        get => _index;
        internal set => SetProperty(ref _index, value);
    }

    /// <summary>
    /// The opcode, in the <c>.opj</c> spelling (<c>ldarg_0</c>); it must be one of <see cref="HookEdits.KnownOpCodes"/>.
    /// </summary>
    public string OpCode
    {
        get => _opCode;
        set
        {
            if (!_owner.IsReadOnly && SetProperty(ref _opCode, value ?? string.Empty))
            {
                OnEdited();
            }
        }
    }

    /// <summary>
    /// How the operand is interpreted.
    /// </summary>
    public OpType OpType
    {
        get => _opType;
        set
        {
            if (!_owner.IsReadOnly && SetProperty(ref _opType, value))
            {
                OnEdited();
            }
        }
    }

    /// <summary>
    /// The operand as text; null or empty means none.
    /// </summary>
    public string? Operand
    {
        get => _operand;
        set
        {
            if (!_owner.IsReadOnly && SetProperty(ref _operand, value))
            {
                OnEdited();
            }
        }
    }

    /// <summary>
    /// Whether the operand refers to another inserted instruction of the hook (an index into the instruction list) rather than an instruction of the method.
    /// </summary>
    public bool ReferencesNewInstruction
    {
        get => _referencesNewInstruction;
        set
        {
            if (!_owner.IsReadOnly && SetProperty(ref _referencesNewInstruction, value))
            {
                OnEdited();
            }
        }
    }

    /// <summary>
    /// Whether the row has a box for its operand: an operand of kind <see cref="OpType.None"/> has none, unless there is text in it that would be stored.
    /// </summary>
    public bool ShowsOperand => _opType != OpType.None || !string.IsNullOrEmpty(_operand);

    /// <summary>
    /// Where a branch operand lands (<c>→ #28 in the IL: ldarg_0</c>); null for a row whose operand is no number of an instruction.
    /// </summary>
    public string? OperandHint => _owner.HintFor(this);

    /// <summary>
    /// What is wrong with the row, in one line; null when it is fine. Only a row that was edited is checked.
    /// </summary>
    public string? Error => IsPending && !IsKnown(_opCode) ? $"'{_opCode}' is not a known IL opcode." : null;

    /// <summary>
    /// The instruction as the hook has it (the project's value), which an unedited row keeps.
    /// </summary>
    internal InstructionData Original { get; set; }

    /// <summary>
    /// Whether the row differs from <see cref="Original"/>.
    /// </summary>
    internal bool IsPending =>
        !string.Equals(_opCode, Original.OpCode, StringComparison.Ordinal)
        || _opType != Original.OpType
        || !string.Equals(NullIfEmpty(_operand), NullIfEmpty(OperandText(Original)), StringComparison.Ordinal)
        || _referencesNewInstruction != Original.ReferencesNewInstruction;

    /// <summary>
    /// The instruction to store: the original for an unedited row, otherwise a new one shaped like the reader's. The opcode must be known.
    /// </summary>
    internal InstructionData ToInstruction() =>
        IsPending
            ? HookEdits.NewInstruction(_opCode, _opType, NullIfEmpty(_operand)) with { ReferencesNewInstruction = _referencesNewInstruction }
            : Original;

    private static bool IsKnown(string opCode) => HookEdits.KnownOpCodes.Contains(opCode, StringComparer.Ordinal);

    private static string? OperandText(InstructionData data) => Convert.ToString(data.Operand, CultureInfo.InvariantCulture);

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    /// <summary>
    /// What the hint is made from may have changed.
    /// </summary>
    internal void RefreshHint() => OnPropertyChanged(nameof(OperandHint));

    private void OnEdited()
    {
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(ShowsOperand));
        RefreshHint();
        _owner.RowEdited();
    }
}
