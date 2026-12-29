using Mono.Cecil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Patching.Weaving;

/// <summary>
/// Turns the injection index of a hook into an index into the weaver's current instructions. Shared by every applier that injects at an
/// index, so they all read <see cref="IndexBase"/> the same way.
/// </summary>
internal static class InjectionIndexResolver
{
    /// <summary>
    /// Resolves <paramref name="configured"/>. <see cref="IndexBase.Modified"/> (the legacy meaning) counts the instructions the weaver holds now,
    /// including those earlier hooks added. <see cref="IndexBase.Original"/> counts the instructions of the vanilla body: the weaver keeps its
    /// copies of them, and where one is now is where the index points.
    /// </summary>
    /// <param name="weaver">The method's weaver.</param>
    /// <param name="method">The hooked method, for messages.</param>
    /// <param name="indexBase">What <paramref name="configured"/> counts against.</param>
    /// <param name="configured">The hook's injection index.</param>
    /// <returns>The index, or the problem when it is outside the body or names an instruction an earlier hook removed.</returns>
    public static InjectionIndexResolution Resolve(ILWeaver weaver, MethodDefinition method, IndexBase indexBase, int configured)
    {
        var index = configured;
        if (indexBase == IndexBase.Original)
        {
            var original = weaver.OriginalInstructions;
            if (index < 0 || index >= original.Count)
            {
                return new InjectionIndexResolution(
                    0,
                    DiagnosticCodes.UnsupportedHookConfiguration,
                    $"The injection index {index} counts the original instructions, but {method.DeclaringType.FullName}::{method.Name} has {original.Count}.");
            }

            index = weaver.Instructions.IndexOf(original[index]);
            if (index < 0)
            {
                return new InjectionIndexResolution(
                    0,
                    DiagnosticCodes.UnsupportedHookConfiguration,
                    $"The injection index {configured} counts the original instructions, but an earlier hook removed that instruction from {method.DeclaringType.FullName}::{method.Name}.");
            }
        }

        if (index < 0 || index >= weaver.Instructions.Count)
        {
            return new InjectionIndexResolution(
                0,
                DiagnosticCodes.InjectionIndexOutOfRange,
                $"The injection index {index} is outside the body of {method.DeclaringType.FullName}::{method.Name}, which has {weaver.Instructions.Count} instructions.");
        }

        return new InjectionIndexResolution(index, null, null);
    }
}
