using System.Collections.Immutable;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Authoring.Importing;

/// <summary>
/// Finds a local, captured ones included, that is read without a value once a snippet stands in place of a range.
/// </summary>
/// <remarks>
/// That is one the range set for the read, when a way from the start of the method through the snippet reaches the read without setting it. Whether a way can
/// really be taken is not known: a condition may have been stored and tested again.
/// </remarks>
internal static class UnsetLocals
{
    /// <summary>
    /// Why the range cannot be replaced by the code, or null.
    /// </summary>
    /// <param name="weaver">The method's weaver, without the code.</param>
    /// <param name="method">The game method.</param>
    /// <param name="range">The replaced instructions.</param>
    /// <param name="copy">The code; at least one instruction.</param>
    /// <param name="locals">The locals the code was compiled with, for their names.</param>
    public static string? Refuse(ILWeaver weaver, MethodDefinition method, ReplacedRange range, SnippetCopy copy, ImmutableArray<SnippetLocal> locals)
    {
        var game = new LocalUses(method, weaver.Instructions, weaver.ExceptionHandlers, weaver.Variables);

        // Only what the range sets can be missing afterwards. Setting a struct sets each of its fields.
        var set = range.Instructions.SelectMany(game.PossiblySetBy).Distinct().ToList();
        if (set.Count == 0)
        {
            return null;
        }

        var code = new LocalUses(method, copy.Instructions, copy.Handlers, [.. weaver.Variables, .. copy.Variables]);
        // The locals of the method come first: that the object of a captured local is gone says more than that the captured local is.
        var missing = set.Concat(game.All.Concat(code.All).Where(use => set.Exists(whole => whole.Covers(use))))
            .Distinct()
            .OrderBy(use => use.Local == LocalUse.InClosure)
            .ThenBy(use => use.Local)
            .ToList();
        var end = range.Start + range.Instructions.Count;
        var replaced = range.Instructions[0];
        List<Instruction> after = [.. weaver.Instructions[..range.Start], .. copy.Instructions, .. weaver.Instructions[end..]];
        var before = new MethodFlow(weaver.Instructions, weaver.ExceptionHandlers);
        var changed = new MethodFlow(after, [.. copy.Handlers, .. weaver.ExceptionHandlers.Except(range.Handlers)], instruction => instruction == replaced ? copy.Instructions[0] : instruction);
        var shift = copy.Instructions.Count - range.Instructions.Count;
        foreach (var use in missing)
        {
            bool SetsAfter(int at) => game.Sets(after[at], use) || code.Sets(after[at], use);
            if (!changed.Reach(0, SetsAfter).Contains(range.Start))
            {
                continue;
            }

            var unset = changed.Reach(range.Start, SetsAfter);
            if (copy.Instructions.Where((instruction, i) => unset.Contains(range.Start + i) && code.Reads(instruction, use)).Any())
            {
                return $"The code reads {Describe(weaver, use, locals)} before it is certain to have a value: the replaced instructions ({range}) set it. Set it first.";
            }

            var given = new HashSet<int>();
            for (var i = range.Start; i < end; i++)
            {
                if (game.PossiblySetBy(weaver.Instructions[i]).Any(part => part.Covers(use)))
                {
                    given.UnionWith(before.Reach(i, at => game.Sets(weaver.Instructions[at], use), goesOnFromStart: true));
                }
            }

            for (var i = 0; i < weaver.Instructions.Count; i++)
            {
                if ((i < range.Start || i >= end) && given.Contains(i) && game.Reads(weaver.Instructions[i], use) && unset.Contains(i < range.Start ? i : i + shift))
                {
                    return $"The game's code still reads {Describe(weaver, use, locals)} (at instruction {i}), which the replaced instructions ({range}) set. "
                        + "Set it in the code, or replace the code that reads it as well.";
                }
            }
        }

        return null;
    }

    private static string Describe(ILWeaver weaver, LocalUse use, ImmutableArray<SnippetLocal> locals)
    {
        var type = use.Local == LocalUse.InClosure ? null : weaver.Variables[use.Local].VariableType;
        var isCompilerMade = type?.Name.StartsWith('<') is true;

        // The path of a captured local starts with the field that holds it.
        var field = use.Path.IndexOf("::", StringComparison.Ordinal) + 2;
        if ((type is null || isCompilerMade) && field >= 2)
        {
            var captured = use.Path[field..use.Path.IndexOf(';', field)];

            return $"the captured local '{locals.FirstOrDefault(local => local.Field == captured)?.Name ?? captured}'";
        }

        var name = locals.FirstOrDefault(local => local.Index == use.Local && local.Field is null)?.Name;

        return name is not null ? $"the local '{name}' (number {use.Local})"
            : isCompilerMade ? $"local number {use.Local}, which holds captured locals ({type!.FullName}),"
            : $"local number {use.Local} ({type!.FullName})";
    }
}
