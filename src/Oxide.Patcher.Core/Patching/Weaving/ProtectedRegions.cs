using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Oxide.Patcher.Patching.Weaving;

/// <summary>
/// Rewrites returns that hooks left inside protected regions: a <c>ret</c> inside a try is invalid IL (CoreCLR rejects it, Mono skips the enclosing
/// finally blocks). After the rewrite those finally blocks run.
/// </summary>
public static class ProtectedRegions
{
    /// <summary>
    /// Replaces each <c>ret</c> inside a try block or a catch or filter handler block with a <c>leave</c> to a single exit
    /// appended to the method (<c>ldloc result; ret</c> for a non-void method, whose value is first stored with
    /// <c>stloc result</c>). Returns inside a finally or fault block or a filter expression cannot leave and are only counted.
    /// When anything is rewritten, a handler that ran to the end of the method ends at the new exit and every short branch
    /// of the method is turned into its long form.
    /// </summary>
    /// <param name="method">A method whose body has already been woven and applied.</param>
    /// <param name="unfixableReturns">Number of returns left in place because they sit in a finally, fault or filter expression block.</param>
    /// <returns>Number of returns moved out of a protected block.</returns>
    public static int LeaveProtectedRegionsBeforeReturning(MethodDefinition method, out int unfixableReturns)
    {
        ArgumentNullException.ThrowIfNull(method);

        unfixableReturns = 0;
        if (!method.HasBody)
        {
            return 0;
        }

        var body = method.Body;
        if (body.ExceptionHandlers.Count == 0)
        {
            return 0;
        }

        var instructions = body.Instructions;
        var returns = new List<int>();
        foreach (var (position, block) in ProtectedReturns(body))
        {
            if (block is null)
            {
                returns.Add(position);
            }
            else
            {
                unfixableReturns++;
            }
        }

        if (returns.Count == 0)
        {
            return 0;
        }

        var isVoid = method.ReturnType.MetadataType == MetadataType.Void;
        VariableDefinition? result = null;
        var exit = Instruction.Create(OpCodes.Ret);
        var exitStart = exit;
        if (!isVoid)
        {
            result = new VariableDefinition(method.ReturnType);
            body.Variables.Add(result);
            body.InitLocals = true;
            exitStart = Instruction.Create(OpCodes.Ldloc, result);
        }

        foreach (var handler in body.ExceptionHandlers)
        {
            handler.HandlerEnd ??= exitStart;
        }

        // From the last return back, so the positions of the earlier ones stay valid while leaves are inserted.
        for (var r = returns.Count - 1; r >= 0; r--)
        {
            var ret = instructions[returns[r]];
            if (result is null)
            {
                ret.OpCode = OpCodes.Leave;
                ret.Operand = exitStart;
            }
            else
            {
                ret.OpCode = OpCodes.Stloc;
                ret.Operand = result;
                instructions.Insert(returns[r] + 1, Instruction.Create(OpCodes.Leave, exitStart));
            }
        }

        if (result is not null)
        {
            instructions.Add(exitStart);
        }

        instructions.Add(exit);

        foreach (var instruction in instructions)
        {
            instruction.OpCode = BranchForms.ToLong(instruction.OpCode);
        }

        return returns.Count;
    }

    /// <summary>
    /// The returns <see cref="LeaveProtectedRegionsBeforeReturning"/> left in place, each with what it calls the block: finally, fault or filter.
    /// </summary>
    /// <param name="method">The method.</param>
    internal static List<(Instruction Return, string Block)> ReturnsThatCannotLeave(MethodDefinition method) =>
        [.. ProtectedReturns(method.Body).Where(r => r.Block is not null).Select(r => (method.Body.Instructions[r.Position], r.Block!))];

    /// <summary>
    /// The position of each <c>ret</c> inside a protected block, with the kind of block that keeps it from leaving; null when it can.
    /// </summary>
    private static List<(int Position, string? Block)> ProtectedReturns(MethodBody body)
    {
        var instructions = body.Instructions;
        var positions = new Dictionary<Instruction, int>(instructions.Count);
        for (var i = 0; i < instructions.Count; i++)
        {
            positions.TryAdd(instructions[i], i);
        }

        int IndexOf(Instruction? instruction) =>
            instruction is not null && positions.TryGetValue(instruction, out var index) ? index : -1;

        var returns = new List<(int Position, string? Block)>();
        for (var i = 0; i < instructions.Count; i++)
        {
            if (instructions[i].OpCode.Code != Code.Ret)
            {
                continue;
            }

            var canLeave = false;
            string? block = null;
            foreach (var handler in body.ExceptionHandlers)
            {
                var handlerStart = IndexOf(handler.HandlerStart);
                var handlerEnd = handler.HandlerEnd is null ? instructions.Count : IndexOf(handler.HandlerEnd);
                if (i >= IndexOf(handler.TryStart) && i < IndexOf(handler.TryEnd))
                {
                    canLeave = true;
                }
                else if (i >= handlerStart && i < handlerEnd)
                {
                    switch (handler.HandlerType)
                    {
                        case ExceptionHandlerType.Finally:
                            block ??= "finally";
                            break;
                        case ExceptionHandlerType.Fault:
                            block ??= "fault";
                            break;
                        default:
                            canLeave = true;
                            break;
                    }
                }
                else if (handler.FilterStart is not null && i >= IndexOf(handler.FilterStart) && i < handlerStart)
                {
                    block ??= "filter";
                }
            }

            if (canLeave || block is not null)
            {
                returns.Add((i, block));
            }
        }

        return returns;
    }
}
