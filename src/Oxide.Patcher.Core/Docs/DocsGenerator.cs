using System.Collections.Immutable;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Docs.Models;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Docs;

/// <summary>
/// Generates the hook documentation (<c>docs.json</c>) of a resolved project for every hook that is not flagged (and does not clone a flagged hook).
/// A hook that cannot be documented completely is still listed, with its <see cref="DocsHook.Error"/> and a diagnostic. The same input gives the same output.
/// </summary>
/// <remarks>
/// The assemblies are patched in memory first, because a hook's arguments may name a local that an earlier hook introduced; the input is only read.
/// No <c>CodeAfterInjection</c> is written.
/// </remarks>
/// <param name="patcher">Patches the assemblies in memory.</param>
/// <param name="localNames">Where the names of locals come from; null names them after their type.</param>
public sealed class DocsGenerator(PatchEngine patcher, ILocalNameSource? localNames = null) : IDocsGenerator
{
    private const string _neverCalledInPlugin = "InitLogging";

    /// <inheritdoc />
    /// <remarks>
    /// Errors and warnings of the in-memory patch run are passed on first and not repeated. When Oxide.Core is missing or unusable,
    /// the per-hook failures it causes are replaced by one Warning (<c>OXP3004</c>).
    /// </remarks>
    public async Task<DocsData> GenerateAsync(ResolvedProject project, IAssemblySource input, IDiagnosticSink diagnostics, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(diagnostics);

        var sink = new OnceSink(diagnostics);
        var loader = new AssemblyLoader(input, sink);
        var (assemblies, report) = await PatchedAssemblies.CreateAsync(patcher, project, input, loader, progress, ct).ConfigureAwait(false);
        Forward(report, sink);
        var resolver = new ArgumentResolver(localNames);
        var builder = new DocsHookBuilder(resolver, new ModifyArgumentAnalyzer(resolver, new FieldTypeLookup(assemblies)));
        var indexes = new AssemblyIndexCache();
        var documented = ImmutableArray.CreateBuilder<DocsHook>();

        foreach (var manifest in project.Manifests)
        {
            var hooksByName = new Dictionary<string, HookDefinition>(StringComparer.Ordinal);
            foreach (var resolved in manifest.Hooks)
            {
                hooksByName.TryAdd(resolved.Hook.Name, resolved.Hook);
            }

            var loaded = false;
            AssemblyIndex? index = null;
            foreach (var resolved in manifest.Hooks)
            {
                ct.ThrowIfCancellationRequested();

                var hook = resolved.Hook;
                if (!IsDocumented(hook, hooksByName))
                {
                    continue;
                }

                if (!loaded)
                {
                    loaded = true;
                    var assembly = assemblies.Get(manifest.AssemblyName);
                    index = assembly is null ? null : indexes.For(assembly);
                }

                documented.Add(index is null
                    ? DocsHookBuilder.Start(hook) with { Error = $"The assembly '{manifest.AssemblyName}' could not be loaded." }
                    : DocumentOne(hook, index, builder, sink));
            }
        }

        return new DocsData(documented.ToImmutable());
    }

    /// <summary>
    /// Passes the Error and Warning diagnostics of the patch run on; the failures a missing Oxide.Core causes become one Warning.
    /// </summary>
    private static void Forward(PatchReport report, IDiagnosticSink sink)
    {
        if (report.Diagnostics.Any(static d => d.Code == DiagnosticCodes.OxideCoreUnavailable))
        {
            sink.Report(new Diagnostic(
                DiagnosticCodes.OxideCoreUnavailable,
                Severity.Warning,
                "Oxide.Core.dll is missing or unusable, so the documentation was made without patching the Simple and C# hooks in: an argument that names a "
                + "local one of them adds cannot be resolved."));
        }

        foreach (var diagnostic in report.Diagnostics)
        {
            if (diagnostic.Severity != Severity.Info && diagnostic.Code != DiagnosticCodes.OxideCoreUnavailable)
            {
                sink.Report(diagnostic);
            }
        }
    }

    private static bool IsDocumented(HookDefinition hook, Dictionary<string, HookDefinition> hooksByName)
    {
        if (hook.Flagged || hook is not (SimpleHook or ModifyHook or CSharpHook) || hook.HookName == _neverCalledInPlugin)
        {
            return false;
        }

        // A clone of a flagged hook is not documented either.
        return hook.BaseHookName is null || !hooksByName.TryGetValue(hook.BaseHookName, out var parent) || !parent.Flagged;
    }

    private static DocsHook DocumentOne(HookDefinition hook, AssemblyIndex index, DocsHookBuilder builder, IDiagnosticSink diagnostics)
    {
        var method = FindMethod(hook, index, out var problem);
        if (method is null)
        {
            diagnostics.Report(new Diagnostic(DiagnosticCodes.HookMethodMissing, Severity.Error, $"Hook '{hook.Name}' is documented without its method: {problem}", hook.Id, hook.AssemblyName));

            return DocsHookBuilder.Start(hook) with { Error = problem };
        }

        var docs = builder.Build(hook, method);
        if (docs.Error is not null)
        {
            var code = hook is ModifyHook ? DiagnosticCodes.InvalidInstructionOperand : DiagnosticCodes.InvalidArgumentToken;
            diagnostics.Report(new Diagnostic(code, Severity.Error, $"Hook '{hook.Name}' is documented without its arguments: {docs.Error}", hook.Id, hook.AssemblyName));
        }

        return docs;
    }

    /// <summary>
    /// Finds the hooked method by name and parameter types; exposure, then return type, only tell apart overloads that differ by those.
    /// </summary>
    private static MethodDefinition? FindMethod(HookDefinition hook, AssemblyIndex index, out string? problem)
    {
        problem = null;
        var signature = hook.Signature;
        if (index.FindType(hook.TypeName) is null)
        {
            problem = $"the type '{hook.TypeName}' does not exist in '{hook.AssemblyName}'.";

            return null;
        }

        var candidates = index.FindMethodByNameAndParameters(hook.TypeName, signature);
        if (candidates.Count > 1)
        {
            candidates = Narrow(candidates, method => MethodSignatures.Of(method).Exposure == signature.Exposure);
        }

        if (candidates.Count > 1)
        {
            candidates = Narrow(candidates, method => method.ReturnType.FullName == signature.ReturnType);
        }

        if (candidates.Count == 1)
        {
            return candidates[0];
        }

        problem = candidates.Count == 0
            ? $"the method '{signature.Name}' with these parameters does not exist in '{hook.TypeName}'."
            : $"{candidates.Count} methods named '{signature.Name}' in '{hook.TypeName}' match its parameters.";

        return null;
    }

    /// <summary>
    /// Passes each (code, hook, assembly) on once, so the docs do not repeat what the patch run already said about a hook or assembly.
    /// </summary>
    private sealed class OnceSink(IDiagnosticSink inner) : IDiagnosticSink
    {
        private readonly HashSet<(string Code, HookId? Hook, string? Assembly, string? Message)> _seen = [];

        public void Report(Diagnostic diagnostic)
        {
            // A diagnostic about neither a hook nor an assembly is only a repeat when its text is the same.
            var message = diagnostic.Hook is null && diagnostic.Assembly is null ? diagnostic.Message : null;
            if (_seen.Add((diagnostic.Code, diagnostic.Hook, diagnostic.Assembly, message)))
            {
                inner.Report(diagnostic);
            }
        }
    }

    private static IReadOnlyList<MethodDefinition> Narrow(IReadOnlyList<MethodDefinition> candidates, Func<MethodDefinition, bool> keep)
    {
        var kept = candidates.Where(keep).ToList();

        return kept.Count == 0 ? candidates : kept;
    }
}
