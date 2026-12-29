using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// One row of the original-IL viewer: an instruction of the original method body, as <see cref="MethodListing"/> read it, in the spelling the Modify editor uses.
/// What it shows of the instruction is fixed when the row is made. <see cref="IsInjectionPoint"/> moves when the hook's injection index changes (the list is not rebuilt
/// for it), and <see cref="Kind"/> and <see cref="Hook"/> say which hook the row is of in the layout that is shown (<see cref="IlLayout"/>), which can also have rows
/// that are not instructions of the listed body: a header, and what the shown hook inserts.
/// </summary>
public sealed partial class ListedInstructionRow : ObservableObject
{
    private const string _branchPrefix = "-> ";

    internal ListedInstructionRow(ListedInstruction source, string? shortOperand = null)
        : this(source, shortOperand, inserted: false)
    {
    }

    private ListedInstructionRow(ListedInstruction source, string? shortOperand, bool inserted)
    {
        ArgumentNullException.ThrowIfNull(source);

        Index = inserted ? -1 : source.Index;
        OffsetText = inserted ? string.Empty : "IL_" + source.Offset.ToString("X4", CultureInfo.InvariantCulture);
        OpCode = OpCodeName(source.OpCode);
        Operand = OperandText(source.Operand);
        ShortOperand = shortOperand ?? Operand;
        IsBranchTarget = source.IsBranchTarget;
        RegionText = source.ProtectedRegion is { } region ? "Region " + region.ToString(CultureInfo.InvariantCulture) : string.Empty;
    }

    private ListedInstructionRow(HookId hook, string name, string detail, bool isOwn, bool isFlagged)
    {
        Index = -1;
        OffsetText = OpCode = Operand = ShortOperand = RegionText = string.Empty;
        Kind = IlRowKind.HookHeader;
        Hook = hook;
        HookName = name;
        Detail = detail;
        IsOwn = isOwn;
        IsFlagged = isFlagged;
    }

    /// <summary>
    /// The position in the listed body: the number an injection index and a branch operand of a Modify instruction use; -1 for a header and for an instruction the shown
    /// hook inserts.
    /// </summary>
    public int Index { get; }

    /// <summary>
    /// What the first column shows: <see cref="Index"/>, a plus for an instruction the shown hook inserts, nothing for a header.
    /// </summary>
    public string NumberText => Kind == IlRowKind.HookHeader ? string.Empty : Index < 0 ? "+" : Index.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// What the row is in the layout that is shown.
    /// </summary>
    [ObservableProperty]
    public partial IlRowKind Kind { get; internal set; }

    /// <summary>
    /// The hook the row is of; null for an instruction of the game, also one the shown hook removes.
    /// </summary>
    [ObservableProperty]
    public partial HookId? Hook { get; internal set; }

    /// <summary>
    /// The name of the hook of a header; null for every other row.
    /// </summary>
    public string? HookName { get; }

    /// <summary>
    /// What a header says beside the name; null for every other row.
    /// </summary>
    public string? Detail { get; }

    /// <summary>
    /// True for the header of the shown hook.
    /// </summary>
    public bool IsOwn { get; }

    /// <summary>
    /// True for the header of a flagged hook.
    /// </summary>
    public bool IsFlagged { get; }

    /// <summary>
    /// The IL offset as ILSpy and ildasm write it: <c>IL_0013</c> (four hexadecimal digits, upper case; more when the method is longer than 64 KB).
    /// </summary>
    public string OffsetText { get; }

    /// <summary>
    /// The opcode in the <c>.opj</c> spelling the Modify editor takes (<c>ldarg_0</c>, <c>constrained</c>), one of <see cref="Oxide.Patcher.App.Editing.HookEdits.KnownOpCodes"/>.
    /// </summary>
    public string OpCode { get; }

    /// <summary>
    /// The operand as <see cref="MethodListing"/> writes it, empty when the opcode takes none, except that a branch is the bare number of its target (<c>12</c>, not
    /// <c>-&gt; 12</c>): that is what the Modify editor takes. A <c>switch</c> keeps its list (<c>-&gt; 4, 9, 15</c>), which has no Modify counterpart.
    /// </summary>
    public string Operand { get; }

    /// <summary>
    /// The operand as the list shows it: a member or a type without assembly, namespace and declaring type (<c>SendInitialState(Connection, bool)</c>); anything else is
    /// <see cref="Operand"/>, which stays what is copied.
    /// </summary>
    public string ShortOperand { get; }

    /// <summary>
    /// True when a branch or switch of the method jumps here.
    /// </summary>
    public bool IsBranchTarget { get; }

    /// <summary>
    /// Which protected region (try, filter or handler block) holds the instruction: <c>Region 1</c> is the first clause of the method's exception table; empty when none.
    /// </summary>
    public string RegionText { get; }

    /// <summary>
    /// True for the instruction the hook's injection index points at (only for an index that counts the original instructions).
    /// </summary>
    [ObservableProperty]
    public partial bool IsInjectionPoint { get; internal set; }

    /// <summary>
    /// A header above the rows of a hook.
    /// </summary>
    internal static ListedInstructionRow Header(HookId hook, string name, string detail, bool isOwn, bool isFlagged) => new(hook, name, detail, isOwn, isFlagged);

    /// <summary>
    /// A row for an instruction the shown hook inserts, which the listed body does not have.
    /// </summary>
    internal static ListedInstructionRow Inserted(ListedInstruction source, HookId hook, string? shortOperand = null) =>
        new(source, shortOperand, inserted: true) { Kind = IlRowKind.OwnHook, Hook = hook };

    /// <summary>
    /// Turns a Cecil opcode name into the <c>.opj</c> spelling: a trailing dot (the prefix opcodes: <c>constrained.</c>) is dropped, the other dots become underscores
    /// (<c>ldarg.0</c> is <c>ldarg_0</c>). The names the Modify editor accepts are <see cref="Oxide.Patcher.App.Editing.HookEdits.KnownOpCodes"/>.
    /// </summary>
    /// <param name="cecilName">The opcode's <c>Name</c> in Cecil.</param>
    /// <returns>The name in the <c>.opj</c> spelling.</returns>
    internal static string OpCodeName(string cecilName)
    {
        ArgumentNullException.ThrowIfNull(cecilName);

        var name = cecilName.EndsWith('.') ? cecilName[..^1] : cecilName;

        return name.Replace('.', '_');
    }

    /// <summary>
    /// A branch operand (<c>-&gt; 12</c>) is shown as the bare number; anything else, a switch list included, is shown as it is.
    /// </summary>
    private static string OperandText(string operand) =>
        operand.StartsWith(_branchPrefix, StringComparison.Ordinal) && int.TryParse(operand.AsSpan(_branchPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? operand[_branchPrefix.Length..]
            : operand;
}
