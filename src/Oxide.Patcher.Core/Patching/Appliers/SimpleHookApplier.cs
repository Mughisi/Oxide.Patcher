using Mono.Cecil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Patching.Appliers;

/// <summary>
/// Applies <see cref="SimpleHook"/>s: injects a call to <c>Oxide.Core.Interface.CallHook</c> (or <c>CallDeprecatedHook</c>) at an
/// instruction index, with the arguments and result handling the hook asks for. The output matches the legacy tool except where noted on <c>SimpleHookRun</c>.
/// </summary>
public sealed class SimpleHookApplier : IHookApplier
{
    /// <inheritdoc />
    public Type HookType => typeof(SimpleHook);

    /// <inheritdoc />
    public HookResult Apply(HookDefinition hook, HookApplyContext context)
    {
        ArgumentNullException.ThrowIfNull(hook);
        ArgumentNullException.ThrowIfNull(context);

        if (hook is not SimpleHook simple)
        {
            return Failed(hook, context, DiagnosticCodes.UnsupportedHookConfiguration, $"The Simple hook applier cannot apply a {hook.GetType().Name}.");
        }

        try
        {
            return new SimpleHookRun(simple, context).Run();
        }
        catch (AssemblyResolutionException ex)
        {
            return Failed(hook, context, DiagnosticCodes.ReferenceResolutionFailed, $"An assembly the hook needs could not be resolved: {ex.Message}");
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException)
        {
            return Failed(hook, context, DiagnosticCodes.ReferenceResolutionFailed, $"The method or a type the hook needs could not be read: {ex.GetType().Name}: {ex.Message}");
        }
#pragma warning disable CA1031 // A bug in the patcher must fail this hook, not the whole run; it gets its own code so it is not mistaken for bad input.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return Failed(hook, context, DiagnosticCodes.InternalError, $"Internal error while applying the hook: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static HookResult Failed(HookDefinition hook, HookApplyContext context, string code, string reason)
    {
        context.Diagnostics.Report(new Diagnostic(code, Severity.Error, reason, hook.Id, hook.AssemblyName));

        return new HookResult(hook.Id, hook.Name, HookOutcome.Failed, reason);
    }
}
