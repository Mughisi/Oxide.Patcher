using Mono.Cecil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Patching.Appliers;

/// <summary>
/// Applies <see cref="ModifyHook"/>s: removes a number of instructions at an instruction index and inserts a list of instructions in
/// their place, each built from an opcode, an operand kind and an operand written as in <c>.opj</c> files. The output matches the legacy tool.
/// </summary>
/// <remarks>
/// <para>
/// Everything is checked and every instruction built before the first change, so a hook that cannot be applied returns
/// <see cref="HookOutcome.Failed"/> with the weaver untouched.
/// </para>
/// <para>
/// Operand types, fields and methods are looked up through <see cref="HookApplyContext.Loader"/>; those of the assembly being patched are resolved
/// against it as it is during the run, so a field added earlier is found.
/// </para>
/// </remarks>
public sealed class ModifyHookApplier : IHookApplier
{
    private readonly AssemblyIndexCache _indexes = new();

    /// <inheritdoc />
    public Type HookType => typeof(ModifyHook);

    /// <inheritdoc />
    public HookResult Apply(HookDefinition hook, HookApplyContext context)
    {
        ArgumentNullException.ThrowIfNull(hook);
        ArgumentNullException.ThrowIfNull(context);

        if (hook is not ModifyHook modify)
        {
            return Failed(hook, context, DiagnosticCodes.UnsupportedHookConfiguration, $"The Modify hook applier cannot apply a {hook.GetType().Name}.");
        }

        try
        {
            return new ModifyHookRun(modify, context, _indexes).Run();
        }
        catch (Exception ex) when (ex is AssemblyResolutionException or ResolutionException or BadImageFormatException)
        {
            return Failed(hook, context, DiagnosticCodes.ReferenceResolutionFailed, $"An assembly or type the hook needs could not be read: {ex.GetType().Name}: {ex.Message}");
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
        context.Diagnostics.Report(new Diagnostic(code, Severity.Error, $"Hook '{hook.Name}': {reason}", hook.Id, hook.AssemblyName));

        return new HookResult(hook.Id, hook.Name, HookOutcome.Failed, reason);
    }
}
