using Mono.Cecil.Cil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Patching.Weaving;

/// <summary>
/// The steps every hook that inserts in front of an existing instruction shares: warning about code that will not run the hook, redirecting the
/// branches that do get redirected (the legacy loop, instruction for instruction), and settling which exception blocks the hook is in.
/// </summary>
internal static class InjectionRedirect
{
    /// <summary>
    /// Warns, changing nothing, when a switch table points at <paramref name="existing"/>. Like the legacy tool, the hook is not put in front of
    /// that jump: a switch case jumps past it.
    /// </summary>
    /// <param name="weaver">The method's weaver.</param>
    /// <param name="existing">The instruction the hook is injected in front of.</param>
    /// <param name="hook">The hook, for the diagnostic.</param>
    /// <param name="diagnostics">Receives the warning.</param>
    public static void WarnWhenSwitchTarget(ILWeaver weaver, Instruction existing, HookDefinition hook, IDiagnosticSink diagnostics)
    {
        if (weaver.Instructions.Any(i => i.Operand is Instruction[] table && Array.IndexOf(table, existing) >= 0))
        {
            Warn(hook, "is injected at an instruction that a switch case jumps to; the hook is skipped by code that reaches the instruction that way.", diagnostics);
        }
    }

    /// <summary>
    /// Moves the edges of exception blocks at <paramref name="existing"/> where the hook needs it (<see cref="BlockEdges"/>), and warns when the
    /// method cannot run, runs a <c>finally</c> block too early or never runs the hook. Call it last, when every jump has its final target.
    /// </summary>
    /// <param name="weaver">The method's weaver, its pointer just after the injected instructions.</param>
    /// <param name="existing">The instruction the hook was injected in front of.</param>
    /// <param name="firstInjected">The first instruction the hook added.</param>
    /// <param name="jumps">What jumped to <paramref name="existing"/> before the hook was injected (<see cref="BlockEdges.JumpsTo"/>).</param>
    /// <param name="hook">The hook, for the diagnostic.</param>
    /// <param name="diagnostics">Receives the warning.</param>
    public static void SettleBlocks(ILWeaver weaver, Instruction existing, Instruction firstInjected, HashSet<Instruction> jumps, HookDefinition hook, IDiagnosticSink diagnostics)
    {
        var problem = BlockEdges.Settle(weaver, existing, firstInjected, jumps) switch
        {
            BlockEdges.Placement.NeverRuns => "is injected in front of a catch, filter, finally or fault block and never runs: its code does not continue into the block, and nothing jumps to it.",
            BlockEdges.Placement.RunsFinallyEarly => "is injected at the start of a try block that a switch or the hook itself also enters, so when the method jumps back to that place the finally block runs too early.",
            BlockEdges.Placement.Broken => "is injected at the edge of a try, catch, filter, finally or fault block in a way no placement of the hook makes valid, so .NET cannot run the patched method: "
                + "a jump, or code without a jump at its end, goes into or out of the block where that is not allowed.",
            _ => null,
        };
        if (problem is not null)
        {
            Warn(hook, problem, diagnostics);
        }
    }

    private static void Warn(HookDefinition hook, string what, IDiagnosticSink diagnostics) =>
        diagnostics.Report(new Diagnostic(DiagnosticCodes.InjectionAtJumpTarget, Severity.Warning, $"Hook '{hook.Name}' {what}", hook.Id, hook.AssemblyName));

    /// <summary>
    /// Points every branch that targeted <paramref name="existing"/> at <paramref name="firstInjected"/>, so code that jumped to the
    /// instruction now runs the injected code first. Instructions inside the injected range (the injected code and <paramref name="existing"/>
    /// itself) are left alone. Call it after the injected instructions were added: <c>weaver.Pointer</c> is then the index of <paramref name="existing"/>.
    /// </summary>
    /// <param name="weaver">The method's weaver, its pointer just after the injected instructions.</param>
    /// <param name="existing">The instruction the hook was injected in front of.</param>
    /// <param name="firstInjected">The first instruction the hook added.</param>
    /// <param name="injectionIndex">The index the hook was injected at.</param>
    public static void RedirectBranches(ILWeaver weaver, Instruction existing, Instruction firstInjected, int injectionIndex)
    {
        for (var i = 0; i < weaver.Instructions.Count; i++)
        {
            var instruction = weaver.Instructions[i];
            if (instruction.Operand is not null && instruction.Operand.Equals(existing))
            {
                // Check if the instruction lies within our injection range
                // If it does, it's an instruction we just injected so we don't want to edit it
                if (i < injectionIndex || i > weaver.Pointer)
                {
                    instruction.Operand = firstInjected;
                }
            }
        }
    }
}
