using Mono.Cecil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.Verification.Il;

/// <summary>
/// Replays the hooks of one method in resolved order on a weaver of its body, so that an <see cref="IndexBase.Modified"/> index can be read against the
/// body it counts. The weaver is never written into the method, so the <see cref="Hash"/> taken first stays valid.
/// </summary>
/// <remarks>
/// Unlike <see cref="PatchEngine"/> it needs the project's new fields to be in the assembly already (<see cref="ReplayServices.AddFields"/>), replays flagged hooks (legacy indexes were written with them in place)
/// and replays a clone whatever happened to its base, so its body can differ from a patched output.
/// </remarks>
internal sealed class MethodReplay
{
    private readonly ReplayServices _services;
    private readonly HookApplyContext _context;
    private readonly ILWeaver _weaver;
    private AnchorBody? _original;

    // True once the body may not be the one patching gives: a flagged hook was replayed or left out, which patching skips, or a hook did not apply here, which
    // patching may apply.
    private bool _unlikePatched;

    private MethodReplay(ReplayServices services, HookApplyContext context, ILWeaver weaver, string hash)
    {
        _services = services;
        _context = context;
        _weaver = weaver;
        Hash = hash;
    }

    /// <summary>
    /// The method.
    /// </summary>
    public MethodDefinition Method => _context.Method;

    /// <summary>
    /// The <see cref="MethodHasher.Hash"/> of the method body as read, before any replay.
    /// </summary>
    public string Hash { get; }

    /// <summary>
    /// Starts the replay of a method; null with the reason when the method has no body or its body cannot be read (Cecil reads lazily).
    /// </summary>
    /// <param name="assembly">The assembly of the method.</param>
    /// <param name="newFields">The new fields of the assembly's manifest.</param>
    /// <param name="method">The method.</param>
    /// <param name="services">What replaying needs.</param>
    /// <param name="problem">Why there is no replay.</param>
    public static MethodReplay? Begin(AssemblyDefinition assembly, IReadOnlyList<NewField> newFields, MethodDefinition method, ReplayServices services, out string? problem)
    {
        problem = null;
        try
        {
            if (!method.HasBody || method.Body is null)
            {
                problem = $"{method.DeclaringType.FullName}::{method.Name} has no body";

                return null;
            }

            var hash = MethodHasher.Hash(method);
            var weaver = new ILWeaver(method.Body, method.Module);
            var context = new HookApplyContext(assembly, method, weaver, services.Oxide, services.Loader, services.HooksById, new DiagnosticList())
            {
                Modifiers = services.Modifiers,
                NewFields = newFields,
            };

            return new MethodReplay(services, context, weaver, hash);
        }
#pragma warning disable CA1031 // A body that cannot be read is reported for its hooks; the others go on.
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
#pragma warning restore CA1031
        {
            problem = $"the body of {method.DeclaringType.FullName}::{method.Name} could not be read: {ex.GetType().Name}: {ex.Message}";

            return null;
        }
    }

    /// <summary>
    /// The instructions <paramref name="indexBase"/> counts: the body as read for <see cref="IndexBase.Original"/>, the weaver as it is now otherwise.
    /// </summary>
    public AnchorBody BodyFor(IndexBase indexBase) =>
        indexBase == IndexBase.Original ? _original ??= AnchorBody.Of(Method) : AnchorBody.Of(_weaver, Method);

    /// <summary>
    /// Applies a hook to the weaver; a hook that does not apply leaves it as it was.
    /// </summary>
    /// <returns>Null when applied or when no applier handles the hook's kind (the engine skips it too); otherwise why it did not apply.</returns>
    public string? Apply(HookDefinition hook)
    {
        _unlikePatched |= hook.Flagged;
        if (!_services.Appliers.TryGet(hook, out var applier))
        {
            return null;
        }

        var snapshot = _weaver.Snapshot();
        string? reason;
        try
        {
            var result = applier.Apply(hook, _context);
            reason = result?.Outcome == HookOutcome.Applied ? null : result?.Reason ?? "the applier returned no result";
        }
#pragma warning disable CA1031 // An applier bug fails this hook's replay only, as in the engine.
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
#pragma warning restore CA1031
        {
            reason = $"{ex.GetType().Name}: {ex.Message}";
        }

        if (reason is not null)
        {
            _weaver.Restore(snapshot);
            _unlikePatched = true;
        }

        return reason;
    }

    /// <summary>
    /// Notes a hook that is not replayed because there is no position to apply it at.
    /// </summary>
    public void LeaveOut() => _unlikePatched = true;

    /// <summary>
    /// Why the hook's index, or what a Modify or C# hook removes from there, lies outside the body the hook counts. Null when it lies inside, for C# code that replaces the whole method wherever its index is, and when that body is not
    /// known: the body as earlier hooks left it, behind one that is flagged or was not replayed. Nothing else that can keep a hook from applying is looked at,
    /// and the weaver is not changed.
    /// </summary>
    public string? Misfit(HookDefinition hook)
    {
        if (HookAnchors.ReplacesMethod(hook) || !HookAnchors.TryGet(hook, out var index, out var indexBase, out _))
        {
            return null;
        }

        var resolution = InjectionIndexResolver.Resolve(_weaver, Method, indexBase, index);
        if (_unlikePatched)
        {
            // Outside whatever the earlier hooks do: the original body is the same, and no hook gives a body a negative index.
            var outsideAnyway = index < 0 || (indexBase == IndexBase.Original && index >= _weaver.OriginalInstructions.Count);

            return outsideAnyway ? resolution.Message : null;
        }

        if (resolution.Message is not null)
        {
            return resolution.Message;
        }

        if (hook is CSharpHook { Mode: CSharpHookMode.Replace } csharp && resolution.Index >= HookAnchors.IndexLimit(hook, _weaver.Instructions.Count))
        {
            return $"The {csharp.ReplaceCount} instruction(s) replaced at index {index} go past the end of {Method.DeclaringType.FullName}::{Method.Name}, which has {_weaver.Instructions.Count}.";
        }

        // The weaver cannot remove the last instruction of a body.
        return hook is ModifyHook { RemoveCount: > 0 } modify && resolution.Index + modify.RemoveCount >= _weaver.Instructions.Count
            ? $"The {modify.RemoveCount} instruction(s) removed at index {index} reach the last one of {Method.DeclaringType.FullName}::{Method.Name}, which cannot be removed."
            : null;
    }
}
