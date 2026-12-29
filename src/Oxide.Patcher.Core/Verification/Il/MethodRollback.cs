using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Oxide.Patcher.Verification.Il;

/// <summary>
/// A copy of a method body taken before its hooks are written into it, so the engine can give the method its original body back when the
/// verifier rejects the woven one. The weaver works on copies of the instructions and replaces the body's lists in <c>Apply</c>, so the
/// original instruction, variable and handler objects are untouched; the copy keeps them, with every instruction's opcode and operand (switch
/// tables by content) and every handler's fields in case anything changed them, and puts them back.
/// </summary>
internal sealed class MethodRollback
{
    private readonly MethodBody _body;
    private readonly Instruction[] _instructions;
    private readonly OpCode[] _opCodes;
    private readonly object?[] _operands;
    private readonly Instruction[]?[] _tables;
    private readonly VariableDefinition[] _variables;
    private readonly (ExceptionHandler Handler, ExceptionHandlerType Type, TypeReference? CatchType, Instruction? TryStart, Instruction? TryEnd, Instruction? FilterStart, Instruction? HandlerStart, Instruction? HandlerEnd)[] _handlers;
    private readonly bool _initLocals;

    private MethodRollback(MethodDefinition method)
    {
        Method = method;
        OriginalToken = method.MetadataToken;
        _body = method.Body;
        _instructions = [.. _body.Instructions];
        _opCodes = Array.ConvertAll(_instructions, i => i.OpCode);
        _operands = Array.ConvertAll(_instructions, i => i.Operand);
        _tables = Array.ConvertAll(_instructions, i => i.Operand is Instruction[] table ? (Instruction[])table.Clone() : null);
        _variables = [.. _body.Variables];
        _handlers = [.. _body.ExceptionHandlers.Select(h => (h, h.HandlerType, h.CatchType, h.TryStart, h.TryEnd, h.FilterStart, h.HandlerStart, h.HandlerEnd))];
        _initLocals = _body.InitLocals;
    }

    /// <summary>
    /// The method.
    /// </summary>
    public MethodDefinition Method { get; }

    /// <summary>
    /// The metadata token of the method when it was read, which is its token in the unpatched assembly.
    /// </summary>
    public MetadataToken OriginalToken { get; }

    /// <summary>
    /// How many local variables the copied body has.
    /// </summary>
    public int VariableCount => _variables.Length;

    /// <summary>
    /// Copies the current body of <paramref name="method"/>, which must have one.
    /// </summary>
    /// <param name="method">A method with a body.</param>
    /// <returns>The copy.</returns>
    public static MethodRollback Capture(MethodDefinition method)
    {
        ArgumentNullException.ThrowIfNull(method);

        return new MethodRollback(method);
    }

    /// <summary>
    /// Puts the copied body back into the method: instructions, variables, exception handlers and the init-locals flag.
    /// </summary>
    public void Restore()
    {
        for (var i = 0; i < _instructions.Length; i++)
        {
            _instructions[i].OpCode = _opCodes[i];
            if (_tables[i] is { } entries)
            {
                entries.CopyTo((Instruction[])_operands[i]!, 0);
            }

            _instructions[i].Operand = _operands[i];
        }

        _body.Instructions.Clear();
        foreach (var instruction in _instructions)
        {
            _body.Instructions.Add(instruction);
        }

        _body.Variables.Clear();
        foreach (var variable in _variables)
        {
            _body.Variables.Add(variable);
        }

        _body.ExceptionHandlers.Clear();
        foreach (var (handler, type, catchType, tryStart, tryEnd, filterStart, handlerStart, handlerEnd) in _handlers)
        {
            handler.HandlerType = type;
            handler.CatchType = catchType;
            handler.TryStart = tryStart;
            handler.TryEnd = tryEnd;
            handler.FilterStart = filterStart;
            handler.HandlerStart = handlerStart;
            handler.HandlerEnd = handlerEnd;
            _body.ExceptionHandlers.Add(handler);
        }

        _body.InitLocals = _initLocals;
        if (!ReferenceEquals(Method.Body, _body))
        {
            Method.Body = _body;
        }
    }
}
