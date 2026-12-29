using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Patching.Preview;

namespace Oxide.Patcher.Patching.Weaving;

/// <summary>
/// An editable copy of one method body that hook appliers insert instructions into. Instruction numbering, pointer behaviour, branch promotion and
/// exception handler fix-ups match the legacy <c>ILWeaver</c>, so hook indexes written for the legacy tool land in the same place.
/// </summary>
/// <remarks>
/// <para>
/// One weaver is shared by all hooks of a method, and <see cref="Apply"/> is called once after the last. <see cref="Pointer"/> is the index new
/// instructions are inserted at; indexes count the instructions now in the weaver, including those earlier hooks inserted.
/// </para>
/// <para>
/// Change the body through the weaver's methods; opcodes of instructions already in the weaver must not be changed from outside (operands may).
/// </para>
/// </remarks>
[SuppressMessage("Naming", "CA1707", Justification = "Legacy helper names kept by the plan (Ldc_I4_n, Stloc_n, Ldloc_n).")]
[SuppressMessage("Naming", "CA1720", Justification = "Pointer is the legacy name of the injection position.")]
public sealed class ILWeaver : IEnumerable<Instruction>
{
    // The legacy short-branch limits, from the start of the branch to the start of its target: the displacement is counted from the end of the
    // 2-byte branch and must fit in a signed byte, so the target may be at most 129 bytes ahead or 126 bytes behind.
    private const int _maxShortForward = 129;
    private const int _maxShortBackward = 126;

    private readonly HashSet<Instruction> _shortBranches = [];
    private int _syncedCount;

    /// <summary>
    /// Copies <paramref name="body"/>: new instruction objects with branch operands, switch tables and exception handlers remapped to the copies; variables are shared.
    /// </summary>
    /// <param name="body">The method body to copy. It is not modified until <see cref="Apply"/> is called with it.</param>
    /// <param name="module">The module the method belongs to; appliers import references into it.</param>
    public ILWeaver(MethodBody body, ModuleDefinition module)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(module);

        Module = module;

        var source = body.Instructions;
        var copies = new Dictionary<Instruction, Instruction>(source.Count);
        Instructions = new List<Instruction>(source.Count);
        foreach (var existing in source)
        {
            var copy = Instruction.Create(OpCodes.Nop);
            copy.OpCode = existing.OpCode;
            copy.Operand = existing.Operand;
            copy.Offset = existing.Offset;
            Instructions.Add(copy);
            copies.TryAdd(existing, copy);
        }

        OriginalInstructions = [.. Instructions];

        // An operand outside the body (malformed input) is kept as it is.
        Instruction? Map(Instruction? instruction) =>
            instruction is not null && copies.TryGetValue(instruction, out var copy) ? copy : instruction;

        foreach (var copy in Instructions)
        {
            switch (copy.Operand)
            {
                case Instruction target:
                    copy.Operand = Map(target);
                    break;
                case Instruction[] table:
                    copy.Operand = Array.ConvertAll(table, t => Map(t)!);
                    break;
            }
        }

        ExceptionHandlers = new List<ExceptionHandler>(body.ExceptionHandlers.Count);
        foreach (var existing in body.ExceptionHandlers)
        {
            ExceptionHandlers.Add(new ExceptionHandler(existing.HandlerType)
            {
                CatchType = existing.CatchType,
                TryStart = Map(existing.TryStart),
                TryEnd = Map(existing.TryEnd),
                FilterStart = Map(existing.FilterStart),
                HandlerStart = Map(existing.HandlerStart),
                HandlerEnd = Map(existing.HandlerEnd),
            });
        }

        Variables = [.. body.Variables];
        Resync();
        Pointer = Instructions.Count - 1;
        OriginalPointer = Pointer;
    }

    /// <summary>
    /// The module of the woven method.
    /// </summary>
    public ModuleDefinition Module { get; }

    /// <summary>
    /// The weaver's copies of the instructions of the body it was created from, in body order, fixed at construction. The objects keep
    /// their identity through inserts, branch promotion and redirects, so <c>weaver.Instructions.IndexOf(OriginalInstructions[i])</c> is where
    /// original instruction i is now, or -1 when a removal took it out (<c>IndexBase.Original</c>).
    /// </summary>
    public IReadOnlyList<Instruction> OriginalInstructions { get; }

    /// <summary>
    /// The instructions, in order. Read freely; change through the weaver's methods.
    /// </summary>
    public List<Instruction> Instructions { get; }

    /// <summary>
    /// The local variables, in order (the variable index is the list index).
    /// </summary>
    public List<VariableDefinition> Variables { get; }

    /// <summary>
    /// The exception handlers; their boundaries are instructions of <see cref="Instructions"/>.
    /// </summary>
    public List<ExceptionHandler> ExceptionHandlers { get; }

    /// <summary>
    /// The index <see cref="Add"/> inserts at; it starts on the last instruction. Valid values are 0 to <c>Instructions.Count</c>.
    /// </summary>
    public int Pointer { get; set; }

    /// <summary>
    /// The injection index the current hook started at (appliers set it together with <see cref="Pointer"/>).
    /// </summary>
    public int OriginalPointer { get; set; }

    /// <summary>
    /// Inserts <paramref name="instruction"/> at <see cref="Pointer"/> (before the instruction there) and advances the pointer past it.
    /// </summary>
    /// <param name="instruction">A new instruction. A local variable opcode from <see cref="Stloc_n"/> or <see cref="Ldloc_n"/> is bound to its variable here.</param>
    /// <returns><paramref name="instruction"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="Pointer"/> is outside 0 to <c>Instructions.Count</c>, or a variable index is not in <see cref="Variables"/>.</exception>
    public Instruction Add(Instruction instruction)
    {
        Insert(Pointer, instruction);
        Pointer++;

        return instruction;
    }

    /// <summary>
    /// Inserts <paramref name="instruction"/> after the one at <paramref name="position"/> and, like the legacy weaver, advances <see cref="Pointer"/> wherever the insertion was.
    /// </summary>
    /// <param name="position">Index of the instruction to insert after; -1 inserts first.</param>
    /// <param name="instruction">A new instruction.</param>
    /// <returns><paramref name="instruction"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="position"/> + 1 is outside 0 to <c>Instructions.Count</c>.</exception>
    public Instruction AddAfter(int position, Instruction instruction)
    {
        Insert(position + 1, instruction);
        Pointer++;

        return instruction;
    }

    /// <summary>
    /// Removes <paramref name="instruction"/>. Branches and exception handlers that refer to it are not changed.
    /// </summary>
    /// <param name="instruction">The instruction to remove.</param>
    /// <returns>False when it is not in the weaver.</returns>
    public bool Remove(Instruction instruction)
    {
        EnsureSynced();
        var index = Instructions.IndexOf(instruction);
        if (index < 0)
        {
            return false;
        }

        Instructions.RemoveAt(index);
        var span = CollectionsMarshal.AsSpan(Instructions);
        var previous = index > 0 ? span[index - 1] : null;
        var next = index < span.Length ? span[index] : null;
        if (previous is not null)
        {
            previous.Next = next;
        }

        if (next is not null)
        {
            next.Previous = previous;
        }

        Shift(index, -instruction.GetSize());
        _shortBranches.Remove(instruction);
        _syncedCount = Instructions.Count;

        return true;
    }

    /// <summary>
    /// Removes <paramref name="count"/> instructions starting at <see cref="Pointer"/>. A handler
    /// with a try, handler start or end boundary among them is removed together with its whole try block; every branch or
    /// switch entry that pointed at a removed instruction then points at the instruction now at <see cref="Pointer"/>.
    /// </summary>
    /// <param name="count">How many instructions to remove; 0 removes nothing.</param>
    /// <returns>False, with nothing removed, when <c>Pointer + count</c> is not below <c>Instructions.Count</c> (the last instruction cannot be removed) or the pointer is negative.</returns>
    public bool RemoveAfter(int count)
    {
        EnsureSynced();
        if (Pointer + count >= Instructions.Count)
        {
            return false;
        }

        if (count <= 0)
        {
            return true;
        }

        if (Pointer < 0)
        {
            return false;
        }

        var removed = new HashSet<Instruction>();
        for (var i = 0; i < count; i++)
        {
            removed.Add(Instructions[Pointer + i]);
        }

        Dictionary<Instruction, int>? positions = null;
        for (var j = ExceptionHandlers.Count - 1; j >= 0; j--)
        {
            var handler = ExceptionHandlers[j];
            if (!Contains(removed, handler.TryStart) && !Contains(removed, handler.TryEnd) &&
                !Contains(removed, handler.HandlerStart) && !Contains(removed, handler.HandlerEnd))
            {
                continue;
            }

            positions ??= Positions();
            var start = IndexIn(positions, handler.TryStart);
            var end = IndexIn(positions, handler.TryEnd);
            if (start >= 0)
            {
                for (var i = start; i < end; i++)
                {
                    removed.Add(Instructions[i]);
                }
            }

            ExceptionHandlers.RemoveAt(j);
        }

        Instructions.RemoveAll(removed.Contains);

        // Every branch and switch case that targeted a removed instruction now targets the instruction at Pointer, which follows the removal.
        if (Pointer < Instructions.Count)
        {
            var replacement = Instructions[Pointer];
            foreach (var instruction in Instructions)
            {
                if (instruction.Operand is Instruction target && removed.Contains(target))
                {
                    instruction.Operand = replacement;
                }
                else if (instruction.Operand is Instruction[] table)
                {
                    for (var i = 0; i < table.Length; i++)
                    {
                        if (removed.Contains(table[i]))
                        {
                            table[i] = replacement;
                        }
                    }
                }
            }
        }

        Resync();

        return true;
    }

    /// <summary>
    /// Adds a local variable at the end of <see cref="Variables"/>.
    /// </summary>
    /// <param name="type">The variable type, already imported into <see cref="Module"/>.</param>
    /// <param name="name">Ignored: Cecil keeps local names in debug information, which the patcher does not write.</param>
    /// <returns>The new variable.</returns>
    public VariableDefinition AddVariable(TypeReference type, string name = "")
    {
        var variable = new VariableDefinition(type);
        Variables.Add(variable);

        return variable;
    }

    /// <summary>
    /// Adds a store to <paramref name="variable"/> at the pointer: <c>stloc.0</c> to <c>stloc.3</c>, <c>stloc.s</c> up to index 255, <c>stloc</c> above.
    /// </summary>
    /// <param name="variable">A variable of <see cref="Variables"/>.</param>
    /// <returns>The added instruction.</returns>
    public Instruction Stloc(VariableDefinition variable) =>
        Add(LocalInstruction(Variables.IndexOf(variable), variable, OpCodes.Stloc_S, OpCodes.Stloc, OpCodes.Stloc_0, OpCodes.Stloc_1, OpCodes.Stloc_2, OpCodes.Stloc_3));

    /// <summary>
    /// Adds a load of <paramref name="variable"/> at the pointer: <c>ldloc.0</c> to <c>ldloc.3</c>, <c>ldloc.s</c> up to index 255, <c>ldloc</c> above.
    /// </summary>
    /// <param name="variable">A variable of <see cref="Variables"/>.</param>
    /// <returns>The added instruction.</returns>
    public Instruction Ldloc(VariableDefinition variable) =>
        Add(LocalInstruction(Variables.IndexOf(variable), variable, OpCodes.Ldloc_S, OpCodes.Ldloc, OpCodes.Ldloc_0, OpCodes.Ldloc_1, OpCodes.Ldloc_2, OpCodes.Ldloc_3));

    /// <summary>
    /// Adds <c>starg</c> (always the long form, as the legacy weaver) for <paramref name="parameter"/> at the pointer.
    /// </summary>
    /// <param name="parameter">The parameter to store into.</param>
    /// <returns>The added instruction.</returns>
    public Instruction Starg(ParameterDefinition parameter) => Add(Instruction.Create(OpCodes.Starg, parameter));

    /// <summary>
    /// Creates a load of <paramref name="parameter"/> by its sequence (<c>this</c> counts as 0): <c>ldarg.0</c> to <c>ldarg.3</c>, <c>ldarg.s</c> up to 255, <c>ldarg</c> above.
    /// </summary>
    /// <param name="parameter">The parameter, or null for <c>ldarg.0</c> (<c>this</c>).</param>
    /// <returns>A new instruction, not added.</returns>
    public static Instruction Ldarg(ParameterDefinition? parameter)
    {
        var n = parameter?.Sequence ?? 0;

        return n switch
        {
            0 => Instruction.Create(OpCodes.Ldarg_0),
            1 => Instruction.Create(OpCodes.Ldarg_1),
            2 => Instruction.Create(OpCodes.Ldarg_2),
            3 => Instruction.Create(OpCodes.Ldarg_3),
            <= byte.MaxValue => Instruction.Create(OpCodes.Ldarg_S, parameter),
            _ => Instruction.Create(OpCodes.Ldarg, parameter),
        };
    }

    /// <summary>
    /// Creates the legacy constant load for <paramref name="n"/>: <c>ldc.i4.0</c> to <c>ldc.i4.8</c>, <c>ldc.i4.s</c> from -128 to 127 (including -1), <c>ldc.i4</c> otherwise.
    /// </summary>
    /// <param name="n">The constant.</param>
    /// <returns>A new instruction, not added.</returns>
    public static Instruction Ldc_I4_n(int n) => n switch
    {
        0 => Instruction.Create(OpCodes.Ldc_I4_0),
        1 => Instruction.Create(OpCodes.Ldc_I4_1),
        2 => Instruction.Create(OpCodes.Ldc_I4_2),
        3 => Instruction.Create(OpCodes.Ldc_I4_3),
        4 => Instruction.Create(OpCodes.Ldc_I4_4),
        5 => Instruction.Create(OpCodes.Ldc_I4_5),
        6 => Instruction.Create(OpCodes.Ldc_I4_6),
        7 => Instruction.Create(OpCodes.Ldc_I4_7),
        8 => Instruction.Create(OpCodes.Ldc_I4_8),
        >= sbyte.MinValue and <= sbyte.MaxValue => Instruction.Create(OpCodes.Ldc_I4_S, (sbyte)n),
        _ => Instruction.Create(OpCodes.Ldc_I4, n),
    };

    /// <summary>
    /// Creates a store to local <paramref name="n"/>: <c>stloc.0</c> to <c>stloc.3</c>; above, <c>stloc.s</c> or <c>stloc</c> whose operand is the index until
    /// <see cref="Add"/> or <see cref="AddAfter"/> binds it to <c>Variables[n]</c>. Inserted any other way, it makes Cecil throw
    /// <see cref="InvalidCastException"/> when the assembly is written.
    /// </summary>
    /// <param name="n">The variable index.</param>
    /// <returns>A new instruction, not added.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="n"/> is negative.</exception>
    public static Instruction Stloc_n(int n) =>
        IndexedLocal(n, OpCodes.Stloc_S, OpCodes.Stloc, OpCodes.Stloc_0, OpCodes.Stloc_1, OpCodes.Stloc_2, OpCodes.Stloc_3);

    /// <summary>
    /// Creates a load of local <paramref name="n"/>; the forms and the binding (only by <see cref="Add"/> or <see cref="AddAfter"/>) are those of <see cref="Stloc_n"/>.
    /// </summary>
    /// <param name="n">The variable index.</param>
    /// <returns>A new instruction, not added.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="n"/> is negative.</exception>
    public static Instruction Ldloc_n(int n) =>
        IndexedLocal(n, OpCodes.Ldloc_S, OpCodes.Ldloc, OpCodes.Ldloc_0, OpCodes.Ldloc_1, OpCodes.Ldloc_2, OpCodes.Ldloc_3);

    /// <summary>
    /// Replaces the variables, instructions and exception handlers of <paramref name="target"/> with the weaver's, after promoting every short branch
    /// whose target is out of short range. A branch that is in range is not touched.
    /// </summary>
    /// <param name="target">Normally the body the weaver was created from.</param>
    public void Apply(MethodBody target)
    {
        ArgumentNullException.ThrowIfNull(target);

        PromoteBranchesOutOfShortRange();
        target.Variables.Clear();
        foreach (var variable in Variables)
        {
            target.Variables.Add(variable);
        }

        target.Instructions.Clear();
        foreach (var instruction in Instructions)
        {
            target.Instructions.Add(instruction);
        }

        target.ExceptionHandlers.Clear();
        foreach (var handler in ExceptionHandlers)
        {
            target.ExceptionHandlers.Add(handler);
        }
    }

    /// <summary>
    /// Captures the weaver's state so that <see cref="Restore"/> can undo whatever happens after it: the engine takes one before each hook and
    /// restores it when the hook fails part way, so a failed hook leaves nothing behind. References imported into the module stay.
    /// </summary>
    /// <returns>The snapshot; it belongs to this weaver and can be restored any number of times.</returns>
    internal WeaverSnapshot Snapshot()
    {
        var instructions = Instructions.ToArray();
        var opCodes = new OpCode[instructions.Length];
        var operands = new object?[instructions.Length];
        var tables = new Instruction[]?[instructions.Length];
        for (var i = 0; i < instructions.Length; i++)
        {
            opCodes[i] = instructions[i].OpCode;
            operands[i] = instructions[i].Operand;
            if (operands[i] is Instruction[] table)
            {
                tables[i] = (Instruction[])table.Clone();
            }
        }

        var handlers = ExceptionHandlers.ToArray();
        var states = Array.ConvertAll(handlers, h => new WeaverSnapshot.HandlerState(h.HandlerType, h.CatchType, h.TryStart, h.TryEnd, h.FilterStart, h.HandlerStart, h.HandlerEnd));

        return new WeaverSnapshot(this, instructions, opCodes, operands, tables, [.. Variables], handlers, states, Pointer, OriginalPointer);
    }

    /// <summary>
    /// Puts back the state captured by <see cref="Snapshot"/>: the same instruction objects with their opcodes and operands, the variables,
    /// the exception handlers and both pointers.
    /// </summary>
    /// <param name="snapshot">A snapshot of this weaver.</param>
    /// <exception cref="ArgumentException">The snapshot was taken from another weaver.</exception>
    internal void Restore(WeaverSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (!ReferenceEquals(snapshot.Owner, this))
        {
            throw new ArgumentException("The snapshot was taken from another weaver.", nameof(snapshot));
        }

        Instructions.Clear();
        Instructions.AddRange(snapshot.Instructions);
        for (var i = 0; i < snapshot.Instructions.Length; i++)
        {
            var instruction = snapshot.Instructions[i];
            instruction.OpCode = snapshot.OpCodes[i];
            if (snapshot.Tables[i] is { } entries)
            {
                var table = (Instruction[])snapshot.Operands[i]!;
                entries.CopyTo(table, 0);
            }

            instruction.Operand = snapshot.Operands[i];
        }

        Variables.Clear();
        Variables.AddRange(snapshot.Variables);

        ExceptionHandlers.Clear();
        for (var i = 0; i < snapshot.Handlers.Length; i++)
        {
            var handler = snapshot.Handlers[i];
            var state = snapshot.HandlerStates[i];
            handler.HandlerType = state.HandlerType;
            handler.CatchType = state.CatchType;
            handler.TryStart = state.TryStart;
            handler.TryEnd = state.TryEnd;
            handler.FilterStart = state.FilterStart;
            handler.HandlerStart = state.HandlerStart;
            handler.HandlerEnd = state.HandlerEnd;
            ExceptionHandlers.Add(handler);
        }

        Pointer = snapshot.Pointer;
        OriginalPointer = snapshot.OriginalPointer;
        Resync();
    }

    /// <summary>
    /// The instructions one per line, each ending in CRLF with newlines inside operands escaped, the text the legacy MSIL hash is computed over.
    /// </summary>
    /// <returns>The listing.</returns>
    public override string ToString()
    {
        EnsureSynced();

        return InstructionListing.Format(Instructions);
    }

    /// <summary>
    /// Enumerates <see cref="Instructions"/>.
    /// </summary>
    /// <returns>The list enumerator.</returns>
    public IEnumerator<Instruction> GetEnumerator() => Instructions.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private void Insert(int index, Instruction instruction)
    {
        ArgumentNullException.ThrowIfNull(instruction);

        EnsureSynced();

        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, Instructions.Count);

        BindIndexedLocal(instruction);

        Instructions.Insert(index, instruction);
        var span = CollectionsMarshal.AsSpan(Instructions);
        var previous = index > 0 ? span[index - 1] : null;
        var next = index + 1 < span.Length ? span[index + 1] : null;
        instruction.Previous = previous;
        instruction.Next = next;
        if (previous is not null)
        {
            previous.Next = instruction;
        }

        if (next is not null)
        {
            next.Previous = instruction;
        }

        instruction.Offset = previous is null ? 0 : previous.Offset + previous.GetSize();
        Shift(index + 1, instruction.GetSize());
        if (BranchForms.IsShort(instruction.OpCode))
        {
            _shortBranches.Add(instruction);
        }

        _syncedCount = Instructions.Count;
        AdjustBranches();
        UpdateExceptionHandlers();
    }

    /// <summary>
    /// Promotes each short branch whose target is now out of the legacy range; run after every insertion, in one pass as the legacy tool did.
    /// </summary>
    private void AdjustBranches()
    {
        List<Instruction>? promote = null;
        foreach (var branch in _shortBranches)
        {
            if (branch.Operand is not Instruction target)
            {
                continue;
            }

            if (!InShortRange(branch, target))
            {
                (promote ??= []).Add(branch);
            }
        }

        if (promote is not null)
        {
            Promote(promote);
        }
    }

    /// <summary>
    /// The <see cref="Apply"/> pass: promotes out-of-range short branches to targets in the weaver until a fixed point.
    /// </summary>
    private void PromoteBranchesOutOfShortRange()
    {
        Resync();
        HashSet<Instruction>? members = null;
        while (true)
        {
            List<Instruction>? promote = null;
            foreach (var branch in _shortBranches)
            {
                if (branch.Operand is not Instruction target || InShortRange(branch, target))
                {
                    continue;
                }

                // A target outside the weaver has no real offset to measure against; leave it as it is.
                members ??= [.. Instructions];
                if (members.Contains(target))
                {
                    (promote ??= []).Add(branch);
                }
            }

            if (promote is null)
            {
                return;
            }

            Promote(promote);
        }
    }

    private static bool InShortRange(Instruction branch, Instruction target) =>
        target.Offset >= branch.Offset
            ? target.Offset - branch.Offset <= _maxShortForward
            : branch.Offset - target.Offset <= _maxShortBackward;

    private void Promote(List<Instruction> branches)
    {
        foreach (var branch in branches)
        {
            branch.OpCode = BranchForms.ToLong(branch.OpCode);
            _shortBranches.Remove(branch);
        }

        Resync();
    }

    /// <summary>
    /// When the instruction before <see cref="Pointer"/> is <c>endfinally</c>, the first handler that ended just after the pointer now ends at it,
    /// so code inserted after a finally block stays outside it.
    /// </summary>
    private void UpdateExceptionHandlers()
    {
        if (Pointer <= 0 || Pointer >= Instructions.Count || ExceptionHandlers.Count == 0 ||
            Instructions[Pointer - 1].OpCode.Code != Code.Endfinally)
        {
            return;
        }

        var oldHandlerEnd = Pointer + 1 < Instructions.Count ? Instructions[Pointer + 1] : null;
        foreach (var handler in ExceptionHandlers)
        {
            if (handler.HandlerStart is null || handler.HandlerEnd != oldHandlerEnd)
            {
                continue;
            }

            handler.HandlerEnd = Instructions[Pointer];
            break;
        }
    }

    private void Shift(int from, int delta)
    {
        var span = CollectionsMarshal.AsSpan(Instructions);
        for (var i = from; i < span.Length; i++)
        {
            span[i].Offset += delta;
        }
    }

    /// <summary>
    /// Resynchronises after a direct change of <see cref="Instructions"/>. Only a changed count is detected, so appliers must change the body through the weaver's methods.
    /// </summary>
    private void EnsureSynced()
    {
        if (Instructions.Count != _syncedCount)
        {
            Resync();
        }
    }

    /// <summary>
    /// Recomputes every offset and link from scratch, and the set of short branches.
    /// </summary>
    private void Resync()
    {
        var span = CollectionsMarshal.AsSpan(Instructions);
        var offset = 0;
        _shortBranches.Clear();
        for (var i = 0; i < span.Length; i++)
        {
            var instruction = span[i];
            instruction.Previous = i == 0 ? null : span[i - 1];
            instruction.Next = i == span.Length - 1 ? null : span[i + 1];
            instruction.Offset = offset;
            offset += instruction.GetSize();
            if (BranchForms.IsShort(instruction.OpCode))
            {
                _shortBranches.Add(instruction);
            }
        }

        _syncedCount = span.Length;
    }

    private Dictionary<Instruction, int> Positions()
    {
        var positions = new Dictionary<Instruction, int>(Instructions.Count);
        for (var i = 0; i < Instructions.Count; i++)
        {
            positions.TryAdd(Instructions[i], i);
        }

        return positions;
    }

    private static int IndexIn(Dictionary<Instruction, int> positions, Instruction? instruction) =>
        instruction is not null && positions.TryGetValue(instruction, out var index) ? index : -1;

    private static bool Contains(HashSet<Instruction> set, Instruction? instruction) =>
        instruction is not null && set.Contains(instruction);

    private void BindIndexedLocal(Instruction instruction)
    {
        if (instruction.Operand is int index &&
            instruction.OpCode.OperandType is OperandType.ShortInlineVar or OperandType.InlineVar)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Variables.Count, nameof(instruction));

            instruction.Operand = Variables[index];
        }
    }

    private static Instruction LocalInstruction(int index, VariableDefinition variable, OpCode shortForm, OpCode longForm, params OpCode[] macros) =>
        index switch
        {
            >= 0 and <= 3 => Instruction.Create(macros[index]),
            > byte.MaxValue => Instruction.Create(longForm, variable),
            _ => Instruction.Create(shortForm, variable), // includes -1, a variable not in the list, as the legacy weaver
        };

    private static Instruction IndexedLocal(int n, OpCode shortForm, OpCode longForm, params OpCode[] macros)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(n);

        if (n <= 3)
        {
            return Instruction.Create(macros[n]);
        }

        var instruction = Instruction.Create(OpCodes.Nop);
        instruction.OpCode = n <= byte.MaxValue ? shortForm : longForm;
        instruction.Operand = n;

        return instruction;
    }
}
