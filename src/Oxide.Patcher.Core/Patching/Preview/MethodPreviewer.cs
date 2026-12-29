using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Il;

namespace Oxide.Patcher.Patching.Preview;

/// <summary>
/// Shows one method as the hooks before a given one leave it, by running the patch engine on just those hooks, so a row number is what an
/// <see cref="IndexBase.Modified"/> index of the next hook counts. Nothing is written.
/// </summary>
/// <remarks>
/// <para>
/// The run has the earlier hooks of the method, the base hooks they build on and the new fields of the project.
/// Returns inside protected blocks are not moved out, so no index counts that step.
/// </para>
/// <para>Previews share nothing, so they may run at the same time.</para>
/// </remarks>
public sealed class MethodPreviewer
{
    private readonly HookApplierRegistry _appliers;
    private readonly FieldInjector _fields;
    private readonly ILogger<PatchEngine> _logger;

    /// <summary>
    /// Creates a previewer.
    /// </summary>
    /// <param name="hookAppliers">One applier per hook kind, the ones the patch engine gets.</param>
    /// <param name="fields">Adds the new fields.</param>
    /// <param name="logger">Receives the lines a patch run writes for the same hooks; give a null logger where those would be taken for a patch run.</param>
    public MethodPreviewer(IReadOnlyList<IHookApplier> hookAppliers, FieldInjector fields, ILogger<PatchEngine> logger)
    {
        ArgumentNullException.ThrowIfNull(hookAppliers);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(logger);

        _appliers = HookApplierRegistry.Create(hookAppliers);
        _fields = fields;
        _logger = logger;
    }

    /// <summary>
    /// Previews one method.
    /// </summary>
    /// <param name="request">The method and where to stop.</param>
    /// <param name="input">The folder a patch run would read: the game's assemblies, their <c>_Original</c> copies and Oxide.Core. It is only read.</param>
    /// <param name="ct">Cancels the preview.</param>
    /// <returns>
    /// The preview, or the problem when the method cannot be shown (the assembly or the method is missing, it has no body, or the hook to stop in front of is not on
    /// it). Both when only the image could not be written. A hook that cannot be applied is not a problem of the preview; it says so itself.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public Task<(MethodPreview? Preview, string? Problem)> PreviewAsync(PreviewRequest request, IAssemblySource input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(input);

        return Task.Run(() => Preview(request, input, ct), ct);
    }

    private (MethodPreview? Preview, string? Problem) Preview(PreviewRequest request, IAssemblySource input, CancellationToken ct)
    {
        try
        {
            var manifests = Trim(request, out var assemblyName);
            var scope = new PreviewScope(assemblyName, request.TypeName, request.Method, request.Before, request.WithImage, [.. request.Project.Manifests.SelectMany(m => m.Modifiers)])
            {
                DescribeOperand = request.DescribeOperand,
                IncludesBefore = request.IncludesBefore,
            };
            var services = new PatchRunServices(_appliers, new ModifierApplier(), _fields, NullMethodVerifier.Instance, _logger);
            var options = new PatchOptions(DryRun: true, ApplyModifiers: false, Verify: false);

            return new PatchRun(services, request.Project with { Manifests = manifests }, options, input, new InMemoryAssemblyStore(), null, ct, scope).ExecutePreview();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Corrupt metadata can throw any type where the method is read; the caller shows why there is no preview.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return (null, $"{request.TypeName}::{request.Method.Name} could not be previewed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The manifests of the run: that of the method with the hooks that matter (added when the project has none), and the new fields of the others. The hooks keep
    /// their order, and a method woven for a base hook gets every hook up to it, so that each method is woven at the same moment as in a run of the whole project.
    /// </summary>
    private static ImmutableArray<ResolvedManifest> Trim(PreviewRequest request, out string assemblyName)
    {
        var all = request.Project.Manifests;
        var target = all.FirstOrDefault(m => string.Equals(m.AssemblyName, request.AssemblyName, StringComparison.OrdinalIgnoreCase))
            ?? new ResolvedManifest(request.AssemblyName, [], [], []);
        assemblyName = target.AssemblyName;
        var trimmed = target with { Hooks = Needed(target.Hooks, request), Modifiers = [] };
        var others = all.Where(m => !ReferenceEquals(m, target) && m.Fields.Length > 0).Select(m => m with { Hooks = [], Modifiers = [] });

        return [trimmed, .. others];
    }

    private static ImmutableArray<ResolvedHook> Needed(ImmutableArray<ResolvedHook> hooks, PreviewRequest request)
    {
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < hooks.Length; i++)
        {
            byName.TryAdd(hooks[i].Hook.Name, i);
        }

        var last = hooks.Length - 1;
        var needed = new bool[hooks.Length];
        var pending = new Queue<int>();
        void Need(int position)
        {
            if (!needed[position])
            {
                needed[position] = true;
                pending.Enqueue(position);
            }
        }

        // Up to and with the last one that counts. The return type is left to the engine, which looks at it only between overloads.
        void NeedMethod(string typeName, MethodSignature method, int upTo)
        {
            for (var i = 0; i <= upTo; i++)
            {
                var hook = hooks[i].Hook;
                if (hook.TypeName == typeName && hook.Signature with { ReturnType = method.ReturnType } == method)
                {
                    Need(i);
                }
            }
        }

        if (request.Before is { } before)
        {
            last = -1;
            for (var i = 0; i < hooks.Length && last < 0; i++)
            {
                last = hooks[i].Hook.Id == before ? i : -1;
            }

            if (last >= 0)
            {
                Need(last);
            }
        }

        NeedMethod(request.TypeName, request.Method, last);
        while (pending.TryDequeue(out var position))
        {
            if (hooks[position].Hook.BaseHookName is { } baseName && byName.TryGetValue(baseName, out var parent))
            {
                NeedMethod(hooks[parent].Hook.TypeName, hooks[parent].Hook.Signature, parent);
            }
        }

        return [.. hooks.Where((_, i) => needed[i])];
    }
}
