using System.Collections.Immutable;
using System.Globalization;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Docs;

namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Reads the original IL of a method as readable rows to show beside a Modify hook. It does no file I/O of its own,
/// but may resolve a declaring type through the module's assembly resolver.
/// </summary>
public static partial class MethodListing
{
    /// <summary>
    /// Lists the instructions of the original body of a method.
    /// </summary>
    /// <param name="method">The method, with its original (unpatched) body.</param>
    /// <returns>One row per instruction in body order; empty when the method has no body.</returns>
    public static ImmutableArray<ListedInstruction> Read(MethodDefinition method)
    {
        ArgumentNullException.ThrowIfNull(method);

        if (!method.HasBody)
        {
            return [];
        }

        var instructions = method.Body.Instructions;
        var positions = new Dictionary<Instruction, int>(instructions.Count);
        for (var i = 0; i < instructions.Count; i++)
        {
            positions.TryAdd(instructions[i], i);
        }

        var targets = new HashSet<int>();
        foreach (var instruction in instructions)
        {
            switch (instruction.Operand)
            {
                case Instruction target when positions.TryGetValue(target, out var position):
                    targets.Add(position);
                    break;
                case Instruction[] switchTargets:
                    foreach (var target in switchTargets)
                    {
                        if (positions.TryGetValue(target, out var switchPosition))
                        {
                            targets.Add(switchPosition);
                        }
                    }

                    break;
            }
        }

        var regions = ProtectedRegionMap(method.Body, positions);
        var edges = BlockEdgeSet(method.Body);
        var rows = ImmutableArray.CreateBuilder<ListedInstruction>(instructions.Count);
        for (var i = 0; i < instructions.Count; i++)
        {
            var instruction = instructions[i];
            rows.Add(new ListedInstruction(i, instruction.Offset, instruction.OpCode.Name, OperandText(instruction, positions), targets.Contains(i), regions[i])
            {
                OperandKind = OperandKind(instruction, method, positions),
                IsBlockEdge = edges.Contains(instruction),
            });
        }

        return rows.MoveToImmutable();
    }

    /// <summary>
    /// Lists what an argument string or a Modify instruction can refer to: <c>this</c> of an instance method, the parameters as <c>a0</c>, <c>a1</c>, and the
    /// locals as <c>l0</c>, <c>l1</c>, each with its readable type. The numbers are the ones the tokens use. A local has no name here: the assembly keeps none.
    /// </summary>
    /// <param name="method">The method, with its original body.</param>
    /// <returns>The symbols, <c>this</c> first, then parameters, then locals; empty when the method has no body.</returns>
    public static ImmutableArray<ScopeSymbol> Symbols(MethodDefinition method)
    {
        ArgumentNullException.ThrowIfNull(method);

        if (!method.HasBody)
        {
            return [];
        }

        var symbols = ImmutableArray.CreateBuilder<ScopeSymbol>(method.Parameters.Count + method.Body.Variables.Count + 1);
        if (method.HasThis)
        {
            symbols.Add(new ScopeSymbol(ScopeKind.This, "this", "this", TypeNames.Readable(method.DeclaringType)));
        }

        for (var i = 0; i < method.Parameters.Count; i++)
        {
            var parameter = method.Parameters[i];
            var name = string.IsNullOrEmpty(parameter.Name) ? null : parameter.Name;
            symbols.Add(new ScopeSymbol(ScopeKind.Parameter, string.Create(CultureInfo.InvariantCulture, $"a{i}"), name, TypeNames.Readable(parameter.ParameterType)) { IsOut = parameter.IsOut });
        }

        for (var i = 0; i < method.Body.Variables.Count; i++)
        {
            symbols.Add(new ScopeSymbol(ScopeKind.Local, string.Create(CultureInfo.InvariantCulture, $"l{i}"), null, TypeNames.Readable(method.Body.Variables[i].VariableType)));
        }

        return symbols.ToImmutable();
    }

    /// <summary>
    /// The instructions where a try, filter or handler block starts, and those just after the end of one.
    /// </summary>
    private static HashSet<Instruction> BlockEdgeSet(MethodBody body) =>
    [
        .. body.ExceptionHandlers
            .SelectMany(handler => new[] { handler.TryStart, handler.TryEnd, handler.FilterStart, handler.HandlerStart, handler.HandlerEnd })
            .OfType<Instruction>(),
    ];

    /// <summary>
    /// For each instruction, the 1-based number of the exception clause whose try, filter or handler block holds it, or null. Where blocks nest the
    /// smallest block wins (the innermost); two of the same size go to the lower clause number.
    /// </summary>
    private static int?[] ProtectedRegionMap(MethodBody body, Dictionary<Instruction, int> positions)
    {
        var count = body.Instructions.Count;
        var result = new int?[count];
        var span = new int[count];
        var handlers = body.ExceptionHandlers;

        int Position(Instruction? instruction) => instruction is not null && positions.TryGetValue(instruction, out var position) ? position : count;

        void Mark(int clause, int start, int end)
        {
            var size = end - start;
            for (var i = Math.Max(start, 0); i < Math.Min(end, count); i++)
            {
                if (result[i] is null || size < span[i])
                {
                    result[i] = clause;
                    span[i] = size;
                }
            }
        }

        for (var h = 0; h < handlers.Count; h++)
        {
            var handler = handlers[h];
            var clause = h + 1;
            Mark(clause, Position(handler.TryStart), Position(handler.TryEnd));
            Mark(clause, Position(handler.HandlerStart), Position(handler.HandlerEnd));
            if (handler.FilterStart is not null)
            {
                Mark(clause, Position(handler.FilterStart), Position(handler.HandlerStart));
            }
        }

        return result;
    }
}
