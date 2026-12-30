using System.Collections.Immutable;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Authoring.Compiling;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Authoring.Importing;

/// <summary>
/// Puts the compiled code of a hook into a game method.
/// </summary>
public static class SnippetImporter
{
    private const string _hasErrors = "The code has errors, so there is nothing to insert.";

    /// <summary>
    /// Inserts the code in front of the instruction at the weaver's pointer. Everything that jumped to that instruction, a switch included, runs the
    /// code first.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The code stands in the same protected blocks as the instruction, as it would if it were written in front of that statement in C#: in front of
    /// the first statement of a <c>try</c> block it is inside the block.
    /// </para>
    /// <para>
    /// In front of the code of an earlier hook it stands in front of that whole code: outside a <c>try</c> block that code starts with, and not repeated
    /// by a loop back to its start.
    /// </para>
    /// <para>
    /// A <c>return</c> stays a <c>ret</c>, also inside a protected block: the engine moves those out once all hooks are in
    /// (<see cref="ProtectedRegions.LeaveProtectedRegionsBeforeReturning"/>).
    /// </para>
    /// </remarks>
    /// <param name="weaver">The method's weaver. Afterwards its pointer stands behind the inserted code.</param>
    /// <param name="method">The method the weaver was made from.</param>
    /// <param name="snippet">The code, compiled for this method and these locals. It is not changed.</param>
    /// <param name="locals">The locals the code was compiled with, in the same order.</param>
    /// <returns>The first inserted instruction, or why the code cannot go there; then the weaver is as it was.</returns>
    public static ImportResult Import(ILWeaver weaver, MethodDefinition method, CompiledSnippet snippet, ImmutableArray<SnippetLocal> locals)
    {
        ArgumentNullException.ThrowIfNull(weaver);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(snippet);

        if (snippet.Body is not { } compiled)
        {
            return Refused(_hasErrors);
        }

        var position = weaver.Pointer;
        if (position < 0 || position >= weaver.Instructions.Count)
        {
            return Refused($"The method has no instruction {position} to put the code in front of; it has {weaver.Instructions.Count}.");
        }

        if (position > 0 && weaver.Instructions[position - 1] is { OpCode.OpCodeType: OpCodeType.Prefix } prefix)
        {
            return Refused($"The code cannot go in front of instruction {position}: it belongs to the {prefix.OpCode.Name} before it.");
        }

        var next = weaver.Instructions[position];
        var copy = SnippetCopy.Make(weaver, method, compiled, locals.IsDefault ? [] : locals, next, SnippetLocals.CanRunAgain(weaver, position));
        if (copy.Problem is not null)
        {
            return Refused(copy.Problem);
        }

        if (copy.Instructions.Count == 0)
        {
            return new ImportResult(null, null);
        }

        if (SnippetPlace.Refuse(weaver, method, position, copy) is { } problem)
        {
            return Refused(problem);
        }

        weaver.Variables.AddRange(copy.Variables);
        var first = Insert(weaver, copy.Instructions);
        var original = weaver.OriginalInstructions.ToHashSet();
        var behind = weaver.ExceptionHandlers.FindAll(handler => handler.TryStart == next && !HoldsAny(weaver, handler, original));
        RedirectJumps(weaver, next, first, position, original, behind);
        MoveEdges(weaver, next, first, behind);

        // Inner blocks come first. They are added last: one that ends the code ends at the game's instruction, where the game's own edges were moved away.
        weaver.ExceptionHandlers.InsertRange(0, copy.Handlers);
        if (copy.Variables.Count > 0)
        {
            method.Body.InitLocals = true;
        }

        return new ImportResult(first, null);
    }

    /// <summary>
    /// Puts the code in place of a number of instructions, from the one at the weaver's pointer on. Everything that jumped to the first of them runs the code.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The code stands in the protected blocks around the range; blocks wholly inside the range go with it. <see cref="ReplacedRange"/> has the rules for a range,
    /// and <see cref="UnsetLocals"/> the one for the locals it sets.
    /// </para>
    /// <para>
    /// Code that does nothing is a <c>nop</c>: a place of its own keeps a jump to the statement apart from a <c>try</c> block that starts behind it.
    /// </para>
    /// </remarks>
    /// <param name="weaver">The method's weaver. Afterwards its pointer stands behind the code, which can be the end of the method.</param>
    /// <param name="method">The method the weaver was made from.</param>
    /// <param name="snippet">The code, compiled for this method and these locals. It is not changed.</param>
    /// <param name="locals">The locals the code was compiled with, in the same order.</param>
    /// <param name="count">The number of instructions to replace.</param>
    /// <returns>The first inserted instruction, or why the code cannot go there; then the weaver is as it was.</returns>
    public static ImportResult Replace(ILWeaver weaver, MethodDefinition method, CompiledSnippet snippet, ImmutableArray<SnippetLocal> locals, int count)
    {
        ArgumentNullException.ThrowIfNull(weaver);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(snippet);

        if (snippet.Body is not { } compiled)
        {
            return Refused(_hasErrors);
        }

        var position = weaver.Pointer;
        var range = new ReplacedRange(weaver, method, position, count);
        if (range.Problem is not null)
        {
            return Refused(range.Problem);
        }

        var copy = SnippetCopy.Make(weaver, method, compiled, locals.IsDefault ? [] : locals, range.Next, SnippetLocals.CanRunAgain(weaver, position));
        if (copy.Instructions.Count == 0)
        {
            copy.Instructions.Add(Instruction.Create(OpCodes.Nop));
        }

        var problem = copy.Problem
            ?? SnippetPlace.Refuse(weaver, method, position, copy)
            ?? (copy.GoesOn ? range.RefuseGoingOn() : null)
            ?? UnsetLocals.Refuse(weaver, method, range, copy, locals.IsDefault ? [] : locals);
        if (problem is not null)
        {
            return Refused(problem);
        }

        weaver.ExceptionHandlers.RemoveAll(range.Handlers.Contains);
        weaver.Variables.AddRange(copy.Variables);
        var first = Insert(weaver, copy.Instructions);
        var replaced = range.Instructions[0];
        weaver.Instructions.ForEach(instruction => RedirectJump(instruction, replaced, first));
        MoveEdges(weaver, replaced, first, []);
        range.Instructions.ForEach(instruction => weaver.Remove(instruction));
        weaver.ExceptionHandlers.InsertRange(0, copy.Handlers);

        // A safeguard: the snippet may read a local that the replaced instructions set.
        method.Body.InitLocals = true;

        return new ImportResult(first, null);
    }

    /// <summary>
    /// Puts the code in place of everything the method has: its instructions, locals and protected blocks.
    /// </summary>
    /// <param name="weaver">The method's weaver. Afterwards its pointer stands at the end of the method, and the injection index it keeps is 0.</param>
    /// <param name="method">The method the weaver was made from; not an instance constructor.</param>
    /// <param name="snippet">The code, compiled as the body of this method. It is not changed.</param>
    /// <param name="locals">The locals the code was compiled with, in the same order. The code cannot use them, since they go with the old body.</param>
    /// <returns>The first instruction of the new body, or why the code cannot be the body; then the weaver is as it was.</returns>
    public static ImportResult ReplaceBody(ILWeaver weaver, MethodDefinition method, CompiledSnippet snippet, ImmutableArray<SnippetLocal> locals)
    {
        ArgumentNullException.ThrowIfNull(weaver);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(snippet);

        if (snippet.Body is not { } compiled)
        {
            return Refused(_hasErrors);
        }

        if (method.IsConstructor && !method.IsStatic)
        {
            return Refused("The whole body of a constructor cannot be replaced: C# code cannot call the constructor of the base type, which every constructor needs.");
        }

        if (weaver.Instructions.Except(weaver.OriginalInstructions).Any())
        {
            return Refused("The body holds the code of an earlier hook, which would be gone. Put this hook in front of the earlier one.");
        }

        var copy = SnippetCopy.Make(weaver, method, compiled, locals.IsDefault ? [] : locals, next: null, clearLocals: false, replacesBody: true);
        if (copy.Problem is not null)
        {
            return Refused(copy.Problem);
        }

        weaver.ExceptionHandlers.Clear();
        for (var i = weaver.Instructions.Count - 1; i >= 0; i--)
        {
            weaver.Remove(weaver.Instructions[i]);
        }

        weaver.Variables.Clear();
        weaver.Variables.AddRange(copy.Variables);
        weaver.Pointer = 0;
        weaver.OriginalPointer = 0;
        var first = Insert(weaver, copy.Instructions);
        weaver.ExceptionHandlers.AddRange(copy.Handlers);
        if (copy.Variables.Count > 0)
        {
            method.Body.InitLocals = true;
        }

        return new ImportResult(first, null);
    }

    private static Instruction Insert(ILWeaver weaver, List<Instruction> instructions)
    {
        // Behind an endfinally, also one of the inserted code, the weaver moves the end of a handler. The edges are moved afterwards, all by one rule.
        var ends = weaver.ExceptionHandlers.ConvertAll(handler => handler.HandlerEnd);
        foreach (var instruction in instructions)
        {
            weaver.Add(instruction);
        }

        for (var i = 0; i < ends.Count; i++)
        {
            weaver.ExceptionHandlers[i].HandlerEnd = ends[i];
        }

        return instructions[0];
    }

    /// <summary>
    /// Whether a block or its handler holds one of the instructions. Without any of the game's, the block came with the code of an earlier hook. The handler
    /// counts too: a hook can have replaced all of the game's code in the <c>try</c> part.
    /// </summary>
    private static bool HoldsAny(ILWeaver weaver, ExceptionHandler handler, HashSet<Instruction> instructions)
    {
        var (start, end) = TryRange(weaver, handler);
        var handlerStart = weaver.Instructions.IndexOf(handler.HandlerStart);
        var handlerEnd = handler.HandlerEnd is null ? weaver.Instructions.Count : weaver.Instructions.IndexOf(handler.HandlerEnd);

        return weaver.Instructions.FindIndex(start, end - start, instructions.Contains) >= 0
            || weaver.Instructions.FindIndex(handlerStart, handlerEnd - handlerStart, instructions.Contains) >= 0;
    }

    private static (int Start, int End) TryRange(ILWeaver weaver, ExceptionHandler handler) =>
        (weaver.Instructions.IndexOf(handler.TryStart), weaver.Instructions.IndexOf(handler.TryEnd));

    /// <summary>
    /// Points the jumps to the game's instruction, those of a switch included, at the inserted code.
    /// </summary>
    /// <remarks>
    /// Two kinds of jump keep their target, both in the code of an earlier hook that the inserted code stands in front of: a loop back to the start of
    /// that code, which repeats only that code, and a jump within a <c>try</c> block that starts there, which would otherwise leave the block.
    /// The code of the earlier hook is taken to reach up to the next instruction of the game.
    /// </remarks>
    private static void RedirectJumps(ILWeaver weaver, Instruction next, Instruction first, int position, HashSet<Instruction> original, List<ExceptionHandler> behind)
    {
        var startsHook = !original.Contains(next) && (position == 0 || original.Contains(weaver.Instructions[position - 1]));
        var hookEnd = weaver.Pointer;
        while (startsHook && hookEnd < weaver.Instructions.Count && !original.Contains(weaver.Instructions[hookEnd]))
        {
            hookEnd++;
        }

        var blocks = behind.ConvertAll(handler => TryRange(weaver, handler));
        for (var i = 0; i < weaver.Instructions.Count; i++)
        {
            var instruction = weaver.Instructions[i];
            var isInserted = i >= position && i <= weaver.Pointer;
            var isLoop = i > weaver.Pointer && i < hookEnd;
            if (isInserted || isLoop || blocks.Exists(block => i >= block.Start && i < block.End))
            {
                continue;
            }

            RedirectJump(instruction, next, first);
        }
    }

    private static void RedirectJump(Instruction instruction, Instruction from, Instruction to)
    {
        if (instruction.Operand == from)
        {
            instruction.Operand = to;
        }
        else if (instruction.Operand is Instruction[] table)
        {
            for (var entry = 0; entry < table.Length; entry++)
            {
                if (table[entry] == from)
                {
                    table[entry] = to;
                }
            }
        }
    }

    /// <summary>
    /// Moves the edges of blocks at the game's instruction to the inserted code. The code is then in exactly the blocks a statement written in front of
    /// the instruction is in: in the <c>try</c> blocks of the game that start there, but not in those of an earlier hook, whose code follows as a whole.
    /// </summary>
    private static void MoveEdges(ILWeaver weaver, Instruction next, Instruction first, List<ExceptionHandler> behind)
    {
        Instruction? Moved(Instruction? edge) => edge == next ? first : edge;
        foreach (var handler in weaver.ExceptionHandlers)
        {
            if (!behind.Contains(handler))
            {
                handler.TryStart = Moved(handler.TryStart);
            }

            handler.TryEnd = Moved(handler.TryEnd);
            handler.FilterStart = Moved(handler.FilterStart);
            handler.HandlerStart = Moved(handler.HandlerStart);
            handler.HandlerEnd = Moved(handler.HandlerEnd);
        }
    }

    private static ImportResult Refused(string problem) => new(null, problem);
}
