using System.Globalization;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Verification.Il;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Patching;

/// <summary>
/// Finds which hook of a method that failed verification made it invalid, by weaving and verifying the method with one hook less at a time,
/// and words the message each of its hooks gets.
/// </summary>
internal sealed partial class PatchRun
{
    /// <summary>
    /// Sets <see cref="Failure.Culprit"/> of each failure it can, or <see cref="Failure.InvalidWithoutHooks"/>; every method has its original body
    /// afterwards. One verification serves all failed methods of the assembly in a round, since each serialises the whole assembly.
    /// </summary>
    private void Attribute(IMethodVerifier verifier, AssemblyDefinition assembly, List<Failure> failures)
    {
        // The bodies are still as verified: the offsets of the errors are those of their instructions.
        foreach (var failure in failures)
        {
            var hooks = failure.Method.Hooks;
            failure.Detail = Describe(failure.Method, failure.Fresh, failure.Method.Owners, hooks[^1]);
            failure.FullDetail = Describe(failure.Method, failure.Fresh, failure.Method.Owners, hooks.Count == 1 ? hooks[0] : null);
        }

        var pending = failures.ToList();
        for (var left = 1; pending.Count > 0; left++)
        {
            var round = new List<(Failure Failure, int Count, InstructionOwners Owners)>();
            foreach (var failure in pending.ToList())
            {
                var count = failure.Method.Hooks.Count - left;
                if (Reweave(assembly, failure.Method, count) is { } owners)
                {
                    round.Add((failure, count, owners));
                }
                else
                {
                    pending.Remove(failure);
                }
            }

            if (round.Count == 0 || Verify(verifier, assembly, round.Select(r => r.Failure.Method), out _) is not { } errors)
            {
                break;
            }

            foreach (var (failure, count, owners) in round)
            {
                var found = errors[failure.Method.Name];
                if (found.Any(e => e.Code == VerifierError.NotVerifiedCode))
                {
                    pending.Remove(failure);
                    continue;
                }

                var fresh = NewErrors(found, failure.Before);
                failure.VerifiedWithoutHooks = count == 0;
                if (fresh.Count == 0)
                {
                    failure.Culprit = failure.Method.Hooks[count];
                    pending.Remove(failure);
                }
                else if (count == 0)
                {
                    failure.InvalidWithoutHooks = fresh;
                    pending.Remove(failure);
                }
                else
                {
                    failure.Detail = Describe(failure.Method, fresh, owners, failure.Method.Hooks[count - 1]);
                }
            }
        }

        foreach (var failure in failures)
        {
            failure.Method.Rollback.Restore();
        }
    }

    /// <summary>
    /// Gives a method its original body and weaves its first <paramref name="count"/> applied hooks into it again, as the run did.
    /// </summary>
    /// <returns>Which hook inserted which instruction, or null when a hook did not apply this time.</returns>
    private InstructionOwners? Reweave(AssemblyDefinition assembly, HookedMethod method, int count)
    {
        method.Rollback.Restore();
        var owners = new InstructionOwners();
        if (count == 0)
        {
            return owners;
        }

        if (CreateWeaver(method.Method, out _) is not { } weaver)
        {
            return null;
        }

        // What the appliers report was reported when the run applied these hooks.
        var context = new HookApplyContext(assembly, method.Method, weaver, _oxide, _loader, _hooksById, new DiagnosticList())
        {
            Modifiers = _modifiers,
            NewFields = Manifests[method.Manifest].Fields,
        };
        foreach (var hook in method.Hooks.Take(count))
        {
            _ct.ThrowIfCancellationRequested();

            var before = Instructions(weaver);
            try
            {
                if (!_services.Appliers.TryGet(hook, out var applier) || applier.Apply(hook, context)?.Outcome != HookOutcome.Applied)
                {
                    return null;
                }
            }
            catch (OperationCanceledException) when (_ct.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // An applier that throws here only leaves the culprit unknown.
            catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                return null;
            }

            owners.Add(weaver, before, hook);
        }

        weaver.Apply(method.Method.Body);
        ProtectedRegions.LeaveProtectedRegionsBeforeReturning(method.Method, out _);

        return owners;
    }

    private static HashSet<Instruction> Instructions(ILWeaver weaver) => new(weaver.Instructions, ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The error earliest in the method (the likely cause of the others) at its instruction in words, then ILVerify's own text of the errors in the same order.
    /// </summary>
    /// <param name="method">The method, its body as verified.</param>
    /// <param name="errors">Its new errors.</param>
    /// <param name="owners">Which hook inserted which instruction of the body.</param>
    /// <param name="subject">The hook the message calls "this hook"; null when the message goes to several.</param>
    private static string Describe(HookedMethod method, List<VerifierError> errors, InstructionOwners owners, HookDefinition? subject)
    {
        List<VerifierError> ordered = [.. errors.OrderBy(e => e.ILOffset ?? int.MaxValue)];
        var error = ordered[0];
        var body = method.Method.Body;
        var text = new StringBuilder();
        var at = error.ILOffset is { } offset ? body.Instructions.LastOrDefault(i => i.Offset <= offset) : null;
        if (at is not null)
        {
            text.Append(CultureInfo.InvariantCulture, $"At `{Format(at)}` ({Where(at, owners, subject)}): {WrongAt(at, error)}.");
            if (LocalOf(at, body) is { } local && local.Index >= method.Rollback.VariableCount && SourceOfType(local, body) is { } source)
            {
                text.Append(CultureInfo.InvariantCulture, $" Local {local.Index} has the type {local.VariableType.FullName}, taken from `{Format(source)}` ({Where(source, owners, subject)}).");
            }

            text.Append(' ');
        }

        text.Append("(ILVerify: ").AppendJoin("; ", ordered.Take(_messagesShown).Select(e => e.Message));
        if (errors.Count > _messagesShown)
        {
            text.Append(CultureInfo.InvariantCulture, $"; and {errors.Count - _messagesShown} more");
        }

        return text.Append(')').ToString();
    }

    private static string WrongAt(Instruction instruction, VerifierError error) =>
        // For an element load ILVerify names the element type of the array alone: what was expected is the operand.
        instruction is { OpCode.Code: Code.Ldelem_Any, Operand: TypeReference element } && error is { Code: "StackUnexpected", Found: { } found, Expected: null }
            ? $"the array holds {VerifierMessages.PlainType(found)} elements, not {element.FullName}"
            : VerifierMessages.Plain(error);

    private static string Where(Instruction instruction, InstructionOwners owners, HookDefinition? subject)
    {
        if (!owners.TryGet(instruction, out var hook, out var index))
        {
            return "in the method's own code";
        }

        var owner = ReferenceEquals(hook, subject) ? "this hook" : $"hook '{hook.Name}'";

        return string.Create(CultureInfo.InvariantCulture, $"instruction {index} of {owner}");
    }

    /// <summary>
    /// An instruction as the hook editor writes it: the opcode name with underscores and the operand in short.
    /// </summary>
    private static string Format(Instruction instruction)
    {
        var operand = instruction.Operand switch
        {
            TypeReference type => type.FullName,
            MemberReference member => $"{member.DeclaringType.FullName}::{member.Name}",
            string text => "\"" + string.Concat(text.Take(40).Select(c => char.IsControl(c) ? ' ' : c)) + "\"",
            VariableDefinition variable => variable.Index.ToString(CultureInfo.InvariantCulture),
            ParameterDefinition parameter => parameter.Name,
            sbyte or byte or int or long or float or double => Convert.ToString(instruction.Operand, CultureInfo.InvariantCulture),
            _ => null,
        };
        var name = instruction.OpCode.Name.Replace('.', '_');

        return operand is null ? name : name + " " + operand;
    }

    private static VariableDefinition? LocalOf(Instruction instruction, MethodBody body)
    {
        var index = instruction.OpCode.Code switch
        {
            Code.Ldloc_0 or Code.Stloc_0 => 0,
            Code.Ldloc_1 or Code.Stloc_1 => 1,
            Code.Ldloc_2 or Code.Stloc_2 => 2,
            Code.Ldloc_3 or Code.Stloc_3 => 3,
            _ => -1,
        };

        return index >= 0 && index < body.Variables.Count ? body.Variables[index] : instruction.Operand as VariableDefinition;
    }

    /// <summary>
    /// The instruction a local a hook added got its type from: the one in front of its first store, when it names one (a Modify hook types the local
    /// after what that call returns, that field holds or that type is).
    /// </summary>
    private static Instruction? SourceOfType(VariableDefinition local, MethodBody body)
    {
        for (var i = 1; i < body.Instructions.Count; i++)
        {
            var instruction = body.Instructions[i];
            if (instruction.OpCode.Code is Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3 or Code.Stloc or Code.Stloc_S && LocalOf(instruction, body) == local)
            {
                var previous = body.Instructions[i - 1];

                return previous.Operand is MethodReference or FieldReference or TypeReference ? previous : null;
            }
        }

        return null;
    }

    /// <summary>
    /// A method as a message names it.
    /// </summary>
    private static string ShortName(MethodDefinition method) => $"{method.DeclaringType.FullName}::{method.Name}";

    /// <summary>
    /// Which hook inserted each inserted instruction of one woven body, and as which of its instructions.
    /// </summary>
    private sealed class InstructionOwners
    {
        private readonly Dictionary<Instruction, (HookDefinition Hook, int Index)> _owners = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// Records the instructions of the weaver that are not in <paramref name="before"/> as <paramref name="hook"/>'s, in order.
        /// </summary>
        public void Add(ILWeaver weaver, HashSet<Instruction> before, HookDefinition hook)
        {
            var index = 0;
            foreach (var instruction in weaver.Instructions.Where(i => !before.Contains(i)))
            {
                _owners[instruction] = (hook, index++);
            }
        }

        public bool TryGet(Instruction instruction, out HookDefinition hook, out int index)
        {
            var found = _owners.TryGetValue(instruction, out var owner);
            (hook, index) = owner;

            return found;
        }
    }

    /// <summary>
    /// A hooked method with errors its unpatched version does not have, and what is known about why.
    /// </summary>
    private sealed class Failure(HookedMethod method, List<VerifierError> before, List<VerifierError> fresh)
    {
        public HookedMethod Method { get; } = method;

        /// <summary>
        /// The errors of the unpatched method.
        /// </summary>
        public List<VerifierError> Before { get; } = before;

        /// <summary>
        /// The new errors with every hook woven.
        /// </summary>
        public List<VerifierError> Fresh { get; } = fresh;

        /// <summary>
        /// The errors in words with every hook woven.
        /// </summary>
        public string FullDetail { get; set; } = string.Empty;

        /// <summary>
        /// The errors in words as they are with the culprit and the hooks before it.
        /// </summary>
        public string Detail { get; set; } = string.Empty;

        public HookDefinition? Culprit { get; set; }

        public bool VerifiedWithoutHooks { get; set; }

        /// <summary>
        /// The new errors of the method with none of its hooks; null when it has none or was not verified so.
        /// </summary>
        public List<VerifierError>? InvalidWithoutHooks { get; set; }

        // The only hook of a method is the cause even when weaving it again told nothing. A method that is invalid without its hooks names none.
        private HookDefinition? AtFault => InvalidWithoutHooks is not null ? null : Culprit ?? (Method.Hooks.Count == 1 ? Method.Hooks[0] : null);

        /// <summary>
        /// The hook that made the method invalid, which every hook of the method is told; null when it could not be determined.
        /// </summary>
        public HookId? CausedBy => AtFault?.Id;

        /// <summary>
        /// The reason <paramref name="hook"/> of the method failed.
        /// </summary>
        public string ReasonFor(HookDefinition hook)
        {
            var name = ShortName(Method.Method);
            if (InvalidWithoutHooks is not null)
            {
                return $"{name} is invalid even without its hooks, so it keeps its original code. Something else, such as a modifier, makes it invalid, possibly together with the hooks. {FullDetail}";
            }

            if (AtFault is not { } culprit)
            {
                return $"{name} is invalid with its hooks, so the method keeps its original code. Which of them causes it could not be determined: "
                    + $"{string.Join(", ", Method.Hooks.Select(h => $"'{h.Name}'"))}. {FullDetail}";
            }

            return ReferenceEquals(hook, culprit)
                ? $"This hook makes {name} invalid, so the method keeps its original code. {Detail}"
                : $"Not applied because hook '{culprit.Name}' on the same method failed verification, so {name} keeps its original code.";
        }
    }
}
