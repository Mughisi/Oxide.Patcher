using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Verification.Il;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The hook stage of a run: every hook of one assembly, method by method, each inside its own failure boundary.
/// </summary>
internal sealed partial class PatchRun
{
    /// <summary>
    /// Applies the hooks of one assembly in resolved order, with one weaver per method, then moves returns left inside protected blocks out of every
    /// hooked method (a <c>ret</c> inside a try is invalid IL). A preview leaves that step out, because the index of a next hook counts the body before it.
    /// </summary>
    private void WeaveHooks(ResolvedManifest manifest, AssemblyDefinition assembly, AssemblyIndex index, int position)
    {
        var offset = _hookResults.Count;
        var hooks = manifest.Hooks;
        var results = new HookResult?[hooks.Length];
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < hooks.Length; i++)
        {
            byName.TryAdd(hooks[i].Hook.Name, i);
        }

        var groups = new List<(MethodDefinition Method, List<int> Hooks)>();
        var groupOf = new Dictionary<MethodDefinition, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < hooks.Length; i++)
        {
            var hook = hooks[i].Hook;
            if (SkipBeforeWeaving(hook, hooks, byName) is { } skipped)
            {
                RecordHook(results, i, hook, skipped);
                continue;
            }

            if (FindMethod(index, hook.AssemblyName, hook.TypeName, hook.Signature, out var problem) is not { } method)
            {
                RecordHook(results, i, hook, Fail(hook, DiagnosticCodes.HookMethodMissing, problem!));
                continue;
            }

            if (!groupOf.TryGetValue(method, out var group))
            {
                group = groups.Count;
                groupOf[method] = group;
                groups.Add((method, []));
            }

            groups[group].Hooks.Add(i);
        }

        if (_previewTarget is { } target && !groupOf.ContainsKey(target))
        {
            groups.Add((target, []));
        }

        var hooked = new List<(MethodDefinition Method, InstructionOwners Owners)>();
        foreach (var (method, positions) in groups)
        {
            var owners = new InstructionOwners();
            if (WeaveMethod(manifest, assembly, method, positions, results, byName, owners) is { } rollback)
            {
                hooked.Add((method, owners));
                var applied = positions.Where(i => results[i]!.Outcome == HookOutcome.Applied).ToList();
                _hookedMethods.Add(new HookedMethod(position, rollback, [.. applied.Select(i => offset + i)], [.. applied.Select(i => hooks[i].Hook)], owners));
            }
        }

        if (_preview is not null)
        {
            DescribePreviewedHooks(manifest, index, results);

            return;
        }

        LeaveProtectedRegions(assembly, hooked);
        _hookResults.AddRange(results!);
    }

    /// <summary>
    /// Skips a hook that is flagged, has a flagged base anywhere up its base chain (the walk stops at a cycle), or has no applier.
    /// </summary>
    private HookResult? SkipBeforeWeaving(HookDefinition hook, IReadOnlyList<ResolvedHook> hooks, Dictionary<string, int> byName)
    {
        if (hook.Flagged)
        {
            return Skip(hook, DiagnosticCodes.FlaggedItemIgnored, "it is flagged" + (string.IsNullOrEmpty(hook.FlagReason) ? string.Empty : ": " + hook.FlagReason));
        }

        var visited = new HashSet<string>(StringComparer.Ordinal) { hook.Name };
        var current = hook;
        while (current.BaseHookName is { } baseName && byName.TryGetValue(baseName, out var position) && visited.Add(baseName))
        {
            current = hooks[position].Hook;
            if (current.Flagged)
            {
                return Skip(hook, DiagnosticCodes.FlaggedItemIgnored, $"its base hook '{current.Name}' is flagged");
            }
        }

        return _services.Appliers.TryGet(hook, out _)
            ? null
            : Skip(hook, DiagnosticCodes.NoApplierForHookKind, $"no applier is registered for {hook.GetType().Name} hooks");
    }

    /// <summary>
    /// Finds the hooked method (exposure, name and parameters; return type only between overloads). Fails the hook when there is none. Any
    /// exception from Cecil's lazy reads (corrupt metadata can throw any type) fails the hook, except cancellation by the run's own token.
    /// </summary>
    private MethodDefinition? FindMethod(AssemblyIndex index, string assemblyName, string typeName, MethodSignature method, out string? problem)
    {
        problem = null;
        try
        {
            if (index.FindType(typeName) is null)
            {
                problem = $"The type '{typeName}' is not in '{assemblyName}'.";
            }
            else if (index.FindMethod(typeName, method) is { } found)
            {
                return found;
            }
            else
            {
                var signature = $"{typeName}::{method.Name}({string.Join(", ", method.Parameters)})";
                problem = index.FindMethodByNameAndParameters(typeName, method).Count > 1
                    ? $"Several methods match {signature} in '{assemblyName}'."
                    : $"No {method.Exposure.ToString().ToLowerInvariant()} method {signature} is in '{assemblyName}'.";
            }
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Corrupt metadata must fail this hook, not the run.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            problem = $"The method could not be looked up: {ex.GetType().Name}: {ex.Message}";
        }

        return null;
    }

    /// <summary>
    /// Weaves the hooks of one method, in order, into one weaver and writes it into the method once. A method without a readable body fails all its hooks.
    /// The original body is kept (a <see cref="MethodRollback"/>) so that verification can give it back.
    /// </summary>
    /// <returns>The copy of the original body when at least one hook was applied and the method body was replaced; null otherwise.</returns>
    private MethodRollback? WeaveMethod(ResolvedManifest manifest, AssemblyDefinition assembly, MethodDefinition method, List<int> positions, HookResult?[] results,
        Dictionary<string, int> byName, InstructionOwners owners)
    {
        var hooks = manifest.Hooks;
        var previewed = ReferenceEquals(method, _previewTarget);
        var weaver = CreateWeaver(method, out var problem);
        if (weaver is null)
        {
            _previewProblem = previewed ? problem : _previewProblem;
            foreach (var i in positions)
            {
                RecordHook(results, i, hooks[i].Hook, Fail(hooks[i].Hook, DiagnosticCodes.HookMethodHasNoBody, problem!), method);
            }

            return null;
        }

        var context = new HookApplyContext(assembly, method, weaver, _oxide, _loader, _hooksById, _diagnostics)
        {
            Modifiers = _modifiers,
            NewFields = manifest.Fields,
        };
        var applied = false;
        foreach (var i in previewed ? PreviewedPositions(positions, hooks) : positions)
        {
            _ct.ThrowIfCancellationRequested();

            var hook = hooks[i].Hook;
            var result = ApplyHook(hook, context, byName, results, owners);
            applied |= result.Outcome == HookOutcome.Applied;
            RecordHook(results, i, hook, result, method);
        }

        if (previewed)
        {
            var own = _preview!.IncludesBefore ? null : positions.Select(i => hooks[i].Hook).FirstOrDefault(h => h.Id == _preview.Before);
            CapturePreview(context, applied, owners, own, byName, results);

            return null;
        }

        if (!applied)
        {
            return null;
        }

        var rollback = MethodRollback.Capture(method);
        weaver.Apply(method.Body);

        return rollback;
    }

    /// <summary>
    /// Applies one hook to the weaver of its method, after its base; a hook that fails leaves the weaver as it was.
    /// </summary>
    private HookResult ApplyHook(HookDefinition hook, HookApplyContext context, Dictionary<string, int> byName, HookResult?[] results, InstructionOwners owners)
    {
        if (BaseNotApplied(hook, byName, results, out var baseAtFault) is { } why)
        {
            return Fail(hook, DiagnosticCodes.BaseHookNotApplied, why) with { CausedBy = baseAtFault };
        }

        _services.Appliers.TryGet(hook, out var applier);
        var weaver = context.Weaver;
        var snapshot = weaver.Snapshot();

        // Asked only in a preview, when verification fails or when a return cannot be moved out of a block.
        var before = _preview is not null || _options.Verify || weaver.ExceptionHandlers.Exists(h => h.HandlerType != ExceptionHandlerType.Catch) ? Instructions(weaver) : null;
        var result = Invoke(applier!, hook, context);
        if (result.Outcome != HookOutcome.Applied)
        {
            weaver.Restore(snapshot);
        }
        else if (before is not null)
        {
            owners.Add(weaver, before, hook);
        }

        return result;
    }

    /// <summary>
    /// Builds the weaver of a method, or says why the method cannot be hooked. Cecil reads bodies lazily, so reading one can throw, with any
    /// exception type for corrupt metadata: every exception but cancellation by the run's own token fails the method's hooks.
    /// </summary>
    private ILWeaver? CreateWeaver(MethodDefinition method, out string? problem)
    {
        var name = $"{method.DeclaringType.FullName}::{method.Name}";
        try
        {
            problem = method switch
            {
                { IsAbstract: true } => $"{name} is abstract and has no body to hook.",
                { IsPInvokeImpl: true } => $"{name} is a P/Invoke method and has no body to hook.",
                { IsRuntime: true } or { IsInternalCall: true } => $"{name} is implemented by the runtime and has no body to hook.",
                { HasBody: false } => $"{name} is extern and has no body to hook.",
                _ => null,
            };
            if (problem is not null)
            {
                return null;
            }

            if (method.Body is { } body)
            {
                return new ILWeaver(body, method.Module);
            }

            problem = $"{name} has no body to hook.";
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Corrupt metadata must fail this method's hooks, not the run.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            problem = $"The body of {name} could not be read: {ex.GetType().Name}: {ex.Message}";
        }

        return null;
    }

    /// <summary>
    /// A hook that builds on a base hook needs the base applied first. <paramref name="atFault"/> is the base hook when it was not applied; it is null
    /// otherwise, and when the base has no result yet (a cycle, or a base on another method).
    /// </summary>
    private static string? BaseNotApplied(HookDefinition hook, Dictionary<string, int> byName, HookResult?[] results, out HookId? atFault)
    {
        atFault = null;
        if (hook.BaseHookName is not { } baseName || !byName.TryGetValue(baseName, out var position))
        {
            return null; // no base, or one the merger already reported missing: the hook stands alone
        }

        if (results[position] is { Outcome: not HookOutcome.Applied } failed)
        {
            atFault = failed.Id;
        }

        return results[position] switch
        {
            null => $"its base hook '{baseName}' is not applied before it (the base hooks form a cycle, or the base is on another method)",
            { Outcome: HookOutcome.Applied } => null,
            var result => $"its base hook '{baseName}' was not applied ({result.Outcome.ToString().ToLowerInvariant()})",
        };
    }

    /// <summary>
    /// The failure boundary of one hook: an applier that throws gives a failed result with a diagnostic, and the run goes on.
    /// </summary>
    private HookResult Invoke(IHookApplier applier, HookDefinition hook, HookApplyContext context)
    {
        try
        {
            return applier.Apply(hook, context)
                ?? Fail(hook, DiagnosticCodes.InternalError, $"The {applier.GetType().Name} returned no result.");
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A bug in one applier must fail that hook, not the run.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return Fail(hook, DiagnosticCodes.InternalError, $"Internal error in {applier.GetType().Name}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Moves returns out of protected blocks in the hooked methods, after the weavers were applied, and reports the hooks whose return cannot be moved, with the way out.
    /// </summary>
    private void LeaveProtectedRegions(AssemblyDefinition assembly, List<(MethodDefinition Method, InstructionOwners Owners)> hooked)
    {
        foreach (var (method, owners) in hooked)
        {
            var name = ShortName(method);
            var moved = ProtectedRegions.LeaveProtectedRegionsBeforeReturning(method, out var unmovable);
            if (moved > 0)
            {
                PatchEngineLog.ReturnsMoved(Logger, moved, name);
            }

            if (unmovable > 0)
            {
                _otherProblems++;
                var returns = ProtectedRegions.ReturnsThatCannotLeave(method);
                var hooks = returns.Select(r => owners.TryGet(r.Return, out var hook, out _) ? hook : null).OfType<HookDefinition>().DistinctBy(h => h.Id).ToList();
                var who = hooks.Count switch
                {
                    0 => "A hook returns",
                    1 => $"Hook '{hooks[0].Name}' returns",
                    _ => $"Hooks {string.Join(", ", hooks.Select(h => $"'{h.Name}'"))} return",
                };
                var message = $"{who} from inside a {returns[0].Block} block of {name}, which .NET does not allow, so the patched method cannot run. "
                    + "Let the hook go on instead (return behavior Continue; no ret in a Modify hook), or inject it outside the block.";
                Report(DiagnosticCodes.UnmovableProtectedReturn, Severity.Error, message, hooks.Count > 0 ? hooks[0].Id : null, assembly.MainModule.Name);
                PatchEngineLog.Problem(Logger, message);
            }
        }
    }

    private HookResult Skip(HookDefinition hook, string code, string reason)
    {
        Report(code, Severity.Warning, $"Hook '{hook.Name}' is ignored: {reason}.", hook.Id, hook.AssemblyName);

        return new HookResult(hook.Id, hook.Name, HookOutcome.Skipped, reason, hook.AssemblyName);
    }

    private HookResult Fail(HookDefinition hook, string code, string reason)
    {
        Report(code, Severity.Error, reason, hook.Id, hook.AssemblyName);

        return new HookResult(hook.Id, hook.Name, HookOutcome.Failed, reason, hook.AssemblyName);
    }

    /// <summary>
    /// Keeps a hook's result at its position in the manifest, logs it (one line per hook) and advances the progress with it.
    /// </summary>
    private void RecordHook(HookResult?[] results, int position, HookDefinition hook, HookResult result, MethodDefinition? method = null)
    {
        results[position] = result.AssemblyName is null ? result with { AssemblyName = hook.AssemblyName } : result;
        _hooksDone++;
        PatchEngineLog.Hook(Logger, result.Outcome, hook.Name, method?.DeclaringType.FullName ?? hook.TypeName, method?.Name ?? hook.Signature.Name, result.Reason);
        Progress(PatchEngine.HooksStage, _hooksDone, _hooksTotal, results[position]);
    }
}
