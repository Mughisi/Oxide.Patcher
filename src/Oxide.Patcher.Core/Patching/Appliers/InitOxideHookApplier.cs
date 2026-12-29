using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Patching.Appliers;

/// <summary>
/// Applies <see cref="InitOxideHook"/>s: inserts a call to <c>Oxide.Core.Interface.Initialize</c>, which loads Oxide into the game, in front of the
/// instruction at the injection index. Branches to that instruction are redirected to the call; a switch case is not, and a warning says so.
/// </summary>
/// <remarks>
/// An index outside the body, or an Oxide.Core without exactly one static <c>Interface.Initialize</c>, fails the hook and leaves the weaver untouched.
/// </remarks>
public sealed class InitOxideHookApplier : IHookApplier
{
    /// <inheritdoc />
    public Type HookType => typeof(InitOxideHook);

    /// <inheritdoc />
    public HookResult Apply(HookDefinition hook, HookApplyContext context)
    {
        ArgumentNullException.ThrowIfNull(hook);
        ArgumentNullException.ThrowIfNull(context);

        if (hook is not InitOxideHook initialize)
        {
            return Failed(hook, context, DiagnosticCodes.UnsupportedHookConfiguration, $"The Initialize Oxide hook applier cannot apply a {hook.GetType().Name}.");
        }

        try
        {
            return Inject(initialize, context);
        }
        catch (AssemblyResolutionException ex)
        {
            return Failed(hook, context, DiagnosticCodes.ReferenceResolutionFailed, $"An assembly the hook needs could not be resolved: {ex.Message}");
        }
#pragma warning disable CA1031 // A bug in the patcher must fail this hook, not the whole run; it gets its own code so it is not mistaken for bad input.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return Failed(hook, context, DiagnosticCodes.InternalError, $"Internal error while applying the hook: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static HookResult Inject(InitOxideHook hook, HookApplyContext context)
    {
        var weaver = context.Weaver;
        var method = context.Method;
        if (context.Oxide is not { HasInitialize: true } oxide)
        {
            return Failed(hook, context, DiagnosticCodes.OxideCoreUnavailable, "Oxide.Core.dll is missing or has no single static Oxide.Core.Interface.Initialize, so the hook cannot call it.");
        }

        var resolution = InjectionIndexResolver.Resolve(weaver, method, hook.IndexBase, hook.InjectionIndex);
        if (!resolution.Succeeded)
        {
            return Failed(hook, context, resolution.Code!, resolution.Message!);
        }

        var initialize = oxide.ResolveInitialize(method.Module);
        if (initialize is null)
        {
            return Failed(hook, context, DiagnosticCodes.OxideCoreUnavailable, "Oxide.Core.Interface.Initialize could not be imported.");
        }

        // Start injecting where requested
        weaver.Pointer = resolution.Index;
        weaver.OriginalPointer = resolution.Index;

        // Get the existing instruction we're going to inject behind
        var existing = weaver.Instructions[weaver.Pointer];
        InjectionRedirect.WarnWhenSwitchTarget(weaver, existing, hook, context.Diagnostics);
        var jumps = BlockEdges.JumpsTo(weaver, existing);

        var firstInjected = weaver.Add(Instruction.Create(OpCodes.Call, initialize));
        InjectionRedirect.RedirectBranches(weaver, existing, firstInjected, resolution.Index);
        InjectionRedirect.SettleBlocks(weaver, existing, firstInjected, jumps, hook, context.Diagnostics);

        return new HookResult(hook.Id, hook.Name, HookOutcome.Applied, null);
    }

    private static HookResult Failed(HookDefinition hook, HookApplyContext context, string code, string reason)
    {
        context.Diagnostics.Report(new Diagnostic(code, Severity.Error, $"Hook '{hook.Name}': {reason}", hook.Id, hook.AssemblyName));

        return new HookResult(hook.Id, hook.Name, HookOutcome.Failed, reason);
    }
}
