using System.Collections.Immutable;
using System.Globalization;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Il;

namespace Oxide.Patcher.Patching;

/// <summary>
/// A run that shows one method instead of patching: the stages up to weaving are those of a real run, so the method shown is the one the engine weaves. Returns
/// inside protected blocks stay where the hooks put them, no modifier is applied, nothing is verified and nothing is written.
/// </summary>
internal sealed partial class PatchRun
{
    private readonly PreviewScope? _preview;
    private MethodDefinition? _previewTarget;
    private MethodPreview? _previewed;
    private string? _previewProblem;

    /// <summary>
    /// Runs the stages a preview needs.
    /// </summary>
    /// <returns>The preview, or why there is none; both when the rows could be read and the image could not be written.</returns>
    public (MethodPreview? Preview, string? Problem) ExecutePreview()
    {
        var scope = _preview ?? throw new InvalidOperationException("The run has no preview scope.");
        LoadOxideCore();
        var assemblies = LoadAssemblies();
        InjectFields(assemblies);
        _ct.ThrowIfCancellationRequested();

        var position = Array.FindIndex([.. Manifests], m => m.AssemblyName == scope.AssemblyName);
        var manifest = Manifests[position];
        if (assemblies[position].Assembly is not { } assembly)
        {
            return (null, assemblies[position].Problem);
        }

        var index = new AssemblyIndex(assembly);
        _previewTarget = FindMethod(index, scope.AssemblyName, scope.TypeName, scope.Method, out var problem);
        if (_previewTarget is null)
        {
            return (null, problem);
        }

        if (scope.Before is { } before)
        {
            var own = manifest.Hooks.FirstOrDefault(h => h.Hook.Id == before)?.Hook;
            if (own is null || !IsOnPreviewedMethod(own, index))
            {
                return (null, $"The hook '{own?.Name ?? before.Value}' is not on {ShortName(_previewTarget)}.");
            }
        }

        WeaveHooks(manifest, assembly, index, position);
        if (_previewed is null || !scope.WithImage)
        {
            return (_previewed, _previewProblem);
        }

        _ct.ThrowIfCancellationRequested();

        var image = TrySerialize(assembly, manifest.AssemblyName);

        return (_previewed with { Image = image }, image is null ? _diagnostics.Items[^1].Message : null);
    }

    // The hooks of the previewed method that a preview applies: those in front of the one it stops at, and that one when it is asked to be in it.
    private IEnumerable<int> PreviewedPositions(List<int> positions, IReadOnlyList<ResolvedHook> hooks)
    {
        foreach (var i in positions)
        {
            var stops = hooks[i].Hook.Id == _preview!.Before;
            if (stops && !_preview.IncludesBefore)
            {
                yield break;
            }

            yield return i;
            if (stops)
            {
                yield break;
            }
        }
    }

    private bool IsOnPreviewedMethod(HookDefinition hook, AssemblyIndex index) =>
        ReferenceEquals(FindMethod(index, hook.AssemblyName, hook.TypeName, hook.Signature, out _), _previewTarget);

    /// <summary>
    /// Reads the previewed method after its earlier hooks: first what <paramref name="own"/> does to it, which is taken back, then the rows. The method has the body the
    /// rows show afterwards.
    /// </summary>
    private void CapturePreview(HookApplyContext context, bool applied, InstructionOwners owners, HookDefinition? own, Dictionary<string, int> byName, HookResult?[] results)
    {
        var weaver = context.Weaver;
        var method = context.Method;
        var ownResult = own is null ? null : PreviewOwn(own, context, byName, results);

        IReadOnlyList<Instruction> original = [.. method.Body.Instructions];
        if (applied)
        {
            weaver.Apply(method.Body);
            original = weaver.OriginalInstructions;
        }

        var originalIndexes = new Dictionary<Instruction, int>(original.Count, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < original.Count; i++)
        {
            originalIndexes[original[i]] = i;
        }

        var body = method.Body.Instructions;
        ImmutableArray<PreviewRow> rows =
        [
            .. MethodListing.Read(method).Select(listed => new PreviewRow(
                listed,
                originalIndexes.TryGetValue(body[listed.Index], out var at) ? at : null,
                owners.TryGet(body[listed.Index], out var hook, out _) ? hook.Id : null)),
        ];
        var changed = rows.Length != original.Count || rows.Any(static r => r.OriginalIndex != r.Instruction.Index);
        _previewed = new MethodPreview(rows, original.Count, [], ownResult, changed, null);
    }

    /// <summary>
    /// Applies the hook the preview stops in front of, reads what it inserted and puts the weaver, the method and the references of its module back.
    /// </summary>
    private PreviewedOwnHook PreviewOwn(HookDefinition own, HookApplyContext context, Dictionary<string, int> byName, HookResult?[] results)
    {
        _ct.ThrowIfCancellationRequested();

        var weaver = context.Weaver;
        var method = context.Method;
        var unwoven = MethodRollback.Capture(method);
        var snapshot = weaver.Snapshot();
        var before = Instructions(weaver);
        var references = method.Module.AssemblyReferences;
        var known = references.ToHashSet();

        var result = ApplyHook(own, context, byName, results, new InstructionOwners());
        ImmutableArray<ListedInstruction> inserted = [];
        ImmutableArray<string?> shortOperands = [];
        if (result.Outcome == HookOutcome.Applied)
        {
            // Read from the method: a local a hook added has its number only once it is in a body.
            weaver.Apply(method.Body);
            var body = method.Body.Instructions;
            inserted = [.. MethodListing.Read(method).Where(listed => !before.Contains(body[listed.Index]))];
            if (_preview!.DescribeOperand is { } describe)
            {
                shortOperands = [.. inserted.Select(listed => describe(body[listed.Index].Operand))];
            }

            unwoven.Restore();
            weaver.Restore(snapshot);
        }

        for (var i = references.Count - 1; i >= 0; i--)
        {
            if (!known.Contains(references[i]))
            {
                references.RemoveAt(i);
            }
        }

        return new PreviewedOwnHook(result.Outcome, result.Reason, inserted) { ShortOperands = shortOperands };
    }

    /// <summary>
    /// Adds the outcome of the earlier hooks to the preview, and that of the hook itself when it was settled before weaving (it is flagged, for example).
    /// </summary>
    private void DescribePreviewedHooks(ResolvedManifest manifest, AssemblyIndex index, HookResult?[] results)
    {
        if (_previewed is null)
        {
            return;
        }

        var earlier = ImmutableArray.CreateBuilder<PreviewedHook>();
        var incomplete = false;
        for (var i = 0; i < results.Length; i++)
        {
            var hook = manifest.Hooks[i].Hook;
            var stops = hook.Id == _preview!.Before;
            if (stops && !_preview.IncludesBefore)
            {
                if (results[i] is { } settled)
                {
                    _previewed = _previewed with { Own = new PreviewedOwnHook(settled.Outcome, settled.Reason, []) };
                }

                break;
            }

            if (results[i] is { } result && IsOnPreviewedMethod(hook, index))
            {
                earlier.Add(new PreviewedHook(hook.Id, result.Outcome, result.Reason));
                incomplete |= LacksOxide(manifest, results, result);
            }

            if (stops)
            {
                break;
            }
        }

        _previewed = _previewed with { Earlier = earlier.ToImmutable(), IsIncomplete = incomplete };
    }

    /// <summary>
    /// Whether a hook failed for want of Oxide.Core or of what it calls in it: the hook itself, or the base hook it builds on. A patch run of a folder that has
    /// them applies it, so a preview without them is not the body that run weaves.
    /// </summary>
    private bool LacksOxide(ResolvedManifest manifest, HookResult?[] results, HookResult result)
    {
        // A hook whose base was not applied names it; the one at the start of that chain says why.
        while (result.CausedBy is { } cause && cause != result.Id && Array.Find(results, r => r?.Id == cause) is { } first)
        {
            result = first;
        }

        if (result.Outcome != HookOutcome.Failed)
        {
            return false;
        }

        return _diagnostics.Items.Any(d => d.Hook == result.Id && d.Code switch
        {
            DiagnosticCodes.OxideCoreUnavailable or DiagnosticCodes.CallHookOverloadMissing => true,

            // An IL hook that calls into Oxide.Core finds nothing to refer to.
            DiagnosticCodes.ReferenceResolutionFailed => _oxide is not { HasCallHook: true } && manifest.Hooks.Any(h => h.Hook.Id == result.Id && NamesOxide(h.Hook)),
            _ => false,
        });
    }

    private static bool NamesOxide(HookDefinition hook) =>
        hook is ModifyHook { Instructions.IsDefaultOrEmpty: false } modify
        && modify.Instructions.Any(static i => i.OpType is OpType.Method or OpType.Field or OpType.Type
            && Convert.ToString(i.Operand, CultureInfo.InvariantCulture)?.Contains("Oxide.Core", StringComparison.OrdinalIgnoreCase) == true);
}
