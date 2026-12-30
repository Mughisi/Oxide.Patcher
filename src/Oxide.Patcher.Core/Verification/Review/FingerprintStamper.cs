using System.Collections.Immutable;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Verification.Il;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// Computes the context fingerprint of every hook that can have one, so that it can be re-anchored after a game update.
/// Nothing is changed: the caller stores the returned fingerprints in the hooks of its layers.
/// </summary>
/// <remarks>
/// <para>
/// A hook is stamped only when the pristine method still has the hook's stored <c>MsilHash</c>. An <see cref="IndexBase.Original"/> index is read against
/// that body; an <see cref="IndexBase.Modified"/> index against the body as the earlier hooks of the method (flagged ones included) changed it.
/// </para>
/// <para>
/// A hook that cannot be stamped gets an information diagnostic (<see cref="DiagnosticCodes.FingerprintNotStamped"/>). What the loader reports
/// (missing or already patched assemblies, a stale <c>_Original</c> copy) is passed on.
/// </para>
/// </remarks>
public static class FingerprintStamper
{
    /// <summary>
    /// Computes the context fingerprints of the project's hooks against the assemblies of <paramref name="input"/>, without replaying C# hooks.
    /// </summary>
    /// <param name="project">The merged project.</param>
    /// <param name="input">Where the assemblies (and Oxide.Core, for replaying Simple and Initialize Oxide hooks) are read from; nothing is written.</param>
    /// <param name="diagnostics">Receives why hooks were not stamped and what the loader reported.</param>
    /// <param name="ct">Cancels the stamping between hooks.</param>
    /// <returns>One entry per stamped hook, in manifest order and resolved hook order.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static ImmutableArray<(HookId Id, string Fingerprint)> Stamp(ResolvedProject project, IAssemblySource input, IDiagnosticSink diagnostics, CancellationToken ct = default) =>
        Stamp(ReplayServices.DefaultAppliers(), project, input, diagnostics, ct);

    /// <summary>
    /// Computes the context fingerprints of the project's hooks against the assemblies of <paramref name="input"/>, replaying the hooks with other appliers.
    /// </summary>
    /// <param name="appliers">The appliers used to replay hooks (one per hook kind, as the engine has).</param>
    /// <param name="project">The merged project.</param>
    /// <param name="input">Where the assemblies (and Oxide.Core, for replaying the hooks that need it) are read from; nothing is written.</param>
    /// <param name="diagnostics">Receives why hooks were not stamped and what the loader reported.</param>
    /// <param name="ct">Cancels the stamping between hooks.</param>
    /// <returns>One entry per stamped hook, in manifest order and resolved hook order.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static ImmutableArray<(HookId Id, string Fingerprint)> Stamp(IReadOnlyList<IHookApplier> appliers, ResolvedProject project, IAssemblySource input,
        IDiagnosticSink diagnostics, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(appliers);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(diagnostics);

        var loader = new AssemblyLoader(input, diagnostics);
        var services = ReplayServices.Create(HookApplierRegistry.Create(appliers), project, input, loader, diagnostics);
        var stamped = ImmutableArray.CreateBuilder<(HookId, string)>();
        foreach (var manifest in project.Manifests.Where(m => !m.Hooks.IsDefaultOrEmpty))
        {
            ct.ThrowIfCancellationRequested();

            var assembly = loader.LoadOriginal(manifest.AssemblyName, null);
            if (assembly is null)
            {
                continue;
            }

            var results = new string?[manifest.Hooks.Length];
            var missing = new Dictionary<int, string>();
            List<MethodGroup> groups;
            try
            {
                groups = MethodGroup.Of(manifest.Hooks, new AssemblyIndex(assembly), missing);
            }
#pragma warning disable CA1031 // An assembly whose type table cannot be read gives no fingerprints; the others go on.
            catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                foreach (var hook in manifest.Hooks)
                {
                    NotStamped(diagnostics, hook.Hook, $"the types of '{manifest.AssemblyName}' could not be read: {ex.GetType().Name}: {ex.Message}");
                }

                continue;
            }

            foreach (var (position, reason) in missing.OrderBy(m => m.Key))
            {
                NotStamped(diagnostics, manifest.Hooks[position].Hook, reason);
            }

            services.AddFields(manifest, assembly);
            foreach (var group in groups)
            {
                StampMethod(assembly, group, manifest, services, results, diagnostics, ct);
            }

            for (var i = 0; i < results.Length; i++)
            {
                if (results[i] is { } fingerprint)
                {
                    stamped.Add((manifest.Hooks[i].Hook.Id, fingerprint));
                }
            }
        }

        return stamped.ToImmutable();
    }

    private static void StampMethod(Mono.Cecil.AssemblyDefinition assembly, MethodGroup group, ResolvedManifest manifest, ReplayServices services, string?[] results, IDiagnosticSink diagnostics, CancellationToken ct)
    {
        var hooks = manifest.Hooks;
        var replay = MethodReplay.Begin(assembly, manifest.Fields, group.Method, services, out var problem);
        if (replay is null)
        {
            foreach (var position in group.Positions)
            {
                NotStamped(diagnostics, hooks[position].Hook, problem!);
            }

            return;
        }

        var notReplayed = new List<(string Name, int Index, string Reason)>();
        foreach (var position in group.Positions)
        {
            ct.ThrowIfCancellationRequested();

            var hook = hooks[position].Hook;
            if (!HookAnchors.TryGet(hook, out var index, out var indexBase, out var anchorLength))
            {
                NotStamped(diagnostics, hook, $"a {hook.GetType().Name} has no injection index");
                replay.Apply(hook);
                continue;
            }

            var body = replay.BodyFor(indexBase);
            var blocking = indexBase == IndexBase.Modified ? notReplayed.Find(f => f.Index <= index) : default;
            if (blocking.Name is not null)
            {
                NotStamped(diagnostics, hook, $"the earlier hook '{blocking.Name}' of its method could not be replayed ({blocking.Reason.TrimEnd('.')}), so its index cannot be counted as the engine counts it");
            }
            else if (!string.Equals(hook.MsilHash, replay.Hash, StringComparison.Ordinal))
            {
                NotStamped(diagnostics, hook, "the method body no longer has the stored hash, so its context would describe other code");
            }
            else if (index < 0 || index >= HookAnchors.IndexLimit(hook, body.Instructions.Count))
            {
                NotStamped(diagnostics, hook, $"its injection index {index} is outside the body ({body.Instructions.Count} instructions)");
            }
            else
            {
                results[position] = ContextFingerprint.ComputeDistinct(body, index, anchorLength);
            }

            if (replay.Apply(hook) is { } reason)
            {
                notReplayed.Add((hook.Name, HookAnchors.ReplacesMethod(hook) ? 0 : index, reason));
            }
        }
    }

    private static void NotStamped(IDiagnosticSink diagnostics, HookDefinition hook, string reason) =>
        diagnostics.Report(new Diagnostic(DiagnosticCodes.FingerprintNotStamped, Severity.Info, $"Hook '{hook.Name}' gets no context fingerprint: {reason}.", hook.Id, hook.AssemblyName));
}
