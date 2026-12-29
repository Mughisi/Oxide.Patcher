using System.Collections.Immutable;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Patching.Appliers;

/// <summary>
/// One application of a Modify hook to one method, reproducing the legacy tool instruction for instruction. Unlike legacy:
/// <list type="bullet">
/// <item>a hook that cannot be applied fails, including one that branches to an instruction it removes (OXP3014);</item>
/// <item>a jump elsewhere to the second or a later removed instruction goes to the inserted instruction with the same number
/// (<see cref="RemovedReferrers"/>), or else to the start of the hook's code with an OXP3016 warning;</item>
/// <item>numbers written as strings are read with the invariant culture.</item>
/// </list>
/// <c>ArgumentOverride</c> is documentation text and is not read while patching.
/// </summary>
internal sealed partial class ModifyHookRun
{
    private readonly ModifyHook _hook;
    private readonly HookApplyContext _context;
    private readonly AssemblyIndexCache _indexes;
    private readonly ILWeaver _weaver;
    private readonly MethodDefinition _method;
    private readonly ModuleDefinition _module;

    // Built before the weaver is touched.
    private readonly List<Instruction> _instructions = [];
    private readonly List<(Instruction Instruction, int Target)> _lateBound = [];
    private readonly List<(Instruction Instruction, int Variable)> _variableOperands = [];
    private readonly List<TypeReference> _newVariables = [];

    private string? _failure;
    private int _injectionIndex;
    private int _bodyLength;
    private int _variableCount;
    private int _position;
    private OpCode _opCode;

    public ModifyHookRun(ModifyHook hook, HookApplyContext context, AssemblyIndexCache indexes)
    {
        _hook = hook;
        _context = context;
        _indexes = indexes;
        _weaver = context.Weaver;
        _method = context.Method;
        _module = _method.Module;
    }

    public HookResult Run()
    {
        if (!Prepare() || !Edit())
        {
            return new HookResult(_hook.Id, _hook.Name, HookOutcome.Failed, _failure ?? "The hook could not be applied.");
        }

        return new HookResult(_hook.Id, _hook.Name, HookOutcome.Applied, null);
    }

    /// <summary>
    /// Checks everything that can be checked and builds every instruction, without changing the weaver.
    /// </summary>
    private bool Prepare()
    {
        var resolution = InjectionIndexResolver.Resolve(_weaver, _method, _hook.IndexBase, _hook.InjectionIndex);
        if (!resolution.Succeeded)
        {
            return Fail(resolution.Code!, resolution.Message!);
        }

        _injectionIndex = resolution.Index;
        _bodyLength = _weaver.Instructions.Count;
        _variableCount = _weaver.Variables.Count;

        // The weaver cannot remove the last instruction of a body: the count must stop short of it.
        if (_hook.RemoveCount < 0 || _injectionIndex + _hook.RemoveCount >= _bodyLength)
        {
            return Fail(
                DiagnosticCodes.InvalidRemoveCount,
                _hook.RemoveCount < 0
                    ? $"The remove count {_hook.RemoveCount} is negative."
                    : $"The remove count {_hook.RemoveCount} at index {_injectionIndex} reaches the last instruction of {_method.DeclaringType.FullName}::{_method.Name}, which has {_bodyLength}; the last instruction cannot be removed.");
        }

        var data = _hook.Instructions.IsDefault ? ImmutableArray<InstructionData>.Empty : _hook.Instructions;

        // We can't possibly be storing a local variable if there's no previous instruction
        var previous = _injectionIndex > 0 ? _weaver.Instructions[_injectionIndex - 1] : null;
        for (var i = 0; i < data.Length; i++)
        {
            _position = i;
            var instructionData = data[i];
            if (!OpCodeTable.TryGet(instructionData.OpCode, out _opCode))
            {
                return Fail(DiagnosticCodes.UnknownOpCode, $"Instruction {i}: '{instructionData.OpCode}' is not an IL opcode name (names are the lower case Cecil OpCodes fields, such as ldarg_0 or brfalse_s).");
            }

            if (previous is not null)
            {
                IntroduceVariableIfNeeded(instructionData, previous);
            }

            if (!TryCreateInstruction(instructionData, out var instruction))
            {
                return false;
            }

            _instructions.Add(instruction);
            previous = instruction;
        }

        // All our instructions are in place, it's time for late binding.
        foreach (var (instruction, target) in _lateBound)
        {
            if (target < 0 || target >= _instructions.Count)
            {
                return Fail(DiagnosticCodes.OperandTargetUnreachable, $"Instruction {_instructions.IndexOf(instruction)}: it refers to inserted instruction {target}, but the hook inserts {_instructions.Count}.");
            }
        }

        return true;
    }

    /// <summary>
    /// The edit proper; nothing in it can be refused any more, the weaver was checked in <see cref="Prepare"/>.
    /// </summary>
    private bool Edit()
    {
        foreach (var type in _newVariables)
        {
            _weaver.AddVariable(type);
        }

        foreach (var (instruction, variable) in _variableOperands)
        {
            instruction.Operand = _weaver.Variables[variable];
        }

        foreach (var (instruction, target) in _lateBound)
        {
            instruction.Operand = _instructions[target];
        }

        // Start injecting where requested
        _weaver.Pointer = _injectionIndex;
        _weaver.OriginalPointer = _injectionIndex;

        // Before the removal: a jump to the first removed instruction then points at the same instruction as these.
        var jumps = BlockEdges.JumpsTo(_weaver, _weaver.Instructions[_injectionIndex + _hook.RemoveCount]);
        if (!RemovedReferrers.TryRemove(_weaver, _hook.RemoveCount, out var removedReferrers))
        {
            return Fail(DiagnosticCodes.InvalidRemoveCount, $"The remove count {_hook.RemoveCount} at index {_injectionIndex} is invalid.");
        }

        // The removal grew to a whole try block: the jumps into the removed range cannot be renumbered safely, so the hook fails
        // rather than send a jump into the middle of the inserted code.
        if (removedReferrers.Grown)
        {
            return Fail(
                DiagnosticCodes.InvalidRemoveCount,
                $"Removing {_hook.RemoveCount} instruction(s) at index {_injectionIndex} cuts into a try block, so {removedReferrers.RemovedCount} would go (the whole try block); "
                + "the jumps into the removed range could not be pointed at the right inserted instructions.");
        }

        if (_instructions.Count == 0)
        {
            ReportJumpsWithoutCounterpart(removedReferrers.RetargetTo(_instructions));

            return true;
        }

        // Get the existing instruction we're going to inject behind
        var existing = _weaver.Instructions[_weaver.Pointer];
        InjectionRedirect.WarnWhenSwitchTarget(_weaver, existing, _hook, _context.Diagnostics);
        foreach (var instruction in _instructions)
        {
            _weaver.Add(instruction);
        }

        InjectionRedirect.RedirectBranches(_weaver, existing, _instructions[0], _injectionIndex);

        // Jumps to the second and later removed instructions go to the inserted instruction at the same place, as the legacy tool's stale offsets did.
        ReportJumpsWithoutCounterpart(removedReferrers.RetargetTo(_instructions));
        InjectionRedirect.SettleBlocks(_weaver, existing, _instructions[0], jumps, _hook, _context.Diagnostics);

        return true;
    }

    private void ReportJumpsWithoutCounterpart(int count)
    {
        if (count > 0)
        {
            _context.Diagnostics.Report(new Diagnostic(
                DiagnosticCodes.RemovedJumpTargetWithoutReplacement,
                Severity.Warning,
                $"Hook '{_hook.Name}' removes {_hook.RemoveCount} instructions and inserts {_instructions.Count}; {count} jump(s) to removed instructions that have no inserted counterpart now run the start of the inserted code (or what follows the removed range).",
                _hook.Id,
                _hook.AssemblyName));
        }
    }

    /// <summary>
    /// A store to a local that does not exist yet adds one, typed after the operand of the instruction in front of it (what a call returned, a field
    /// holds, or a type). The local is only recorded here and added to the weaver by <see cref="Edit"/>.
    /// </summary>
    private void IntroduceVariableIfNeeded(InstructionData data, Instruction previous)
    {
        if (!IsStoreLocal(data, out var index) || index < _variableCount)
        {
            return;
        }

        TypeReference type;

        // There are other instruction types that we could conceivably get types from, but this cover most use cases for now
        switch (previous.Operand)
        {
            case MethodReference method:
                type = method.ReturnType;
                break;

            case FieldReference field:
                type = field.FieldType;
                break;

            case TypeReference typeReference:
                type = typeReference;
                break;

            default:
                return;
        }

        _newVariables.Add(type);
        _variableCount++;
    }

    private bool IsStoreLocal(InstructionData data, out int index)
    {
        index = 0;
        switch (_opCode.Code)
        {
            case Code.Stloc_0:
                return true;
            case Code.Stloc_1:
                index = 1;

                return true;
            case Code.Stloc_2:
                index = 2;

                return true;
            case Code.Stloc_3:
                index = 3;

                return true;
            case Code.Stloc or Code.Stloc_S:
                // An operand that is no number is reported when the instruction is built.
                return data.Operand is not null && TryToInt32(data.Operand, out index);
            default:
                return false;
        }
    }

    private string Describe(string detail) => $"Instruction {_position} ({_opCode.Name}): {detail}";

    private bool Fail(string code, string message)
    {
        _failure = message;
        _context.Diagnostics.Report(new Diagnostic(code, Severity.Error, $"Hook '{_hook.Name}': {message}", _hook.Id, _hook.AssemblyName));

        return false;
    }
}
