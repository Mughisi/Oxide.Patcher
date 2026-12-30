using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Verification.Il;

/// <summary>
/// What replaying hooks needs: the appliers, Oxide.Core, the loader and every hook by id (what <see cref="HookApplyContext"/> carries).
/// </summary>
internal sealed class ReplayServices
{
    private const string _defaultOxideCore = "Oxide.Core.dll";

    private ReplayServices(HookApplierRegistry appliers, OxideInterface? oxide, AssemblyLoader loader, IReadOnlyDictionary<HookId, HookDefinition> hooksById,
        IReadOnlyList<ModifierDefinition> modifiers)
    {
        Appliers = appliers;
        Oxide = oxide;
        Loader = loader;
        HooksById = hooksById;
        Modifiers = modifiers;
    }

    public HookApplierRegistry Appliers { get; }

    public OxideInterface? Oxide { get; }

    public AssemblyLoader Loader { get; }

    public IReadOnlyDictionary<HookId, HookDefinition> HooksById { get; }

    public IReadOnlyList<ModifierDefinition> Modifiers { get; }

    /// <summary>
    /// The appliers of this assembly (Simple, Modify, Initialize Oxide). The one for C# hooks is in Oxide.Patcher.Authoring; without it those hooks are not replayed.
    /// </summary>
    public static IReadOnlyList<IHookApplier> DefaultAppliers() => [new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier()];

    /// <summary>
    /// Adds the new fields of a manifest to its assembly, as patching does before it applies hooks; once, before the first replay. A field that cannot be added is left
    /// out without a word: the verification reports it.
    /// </summary>
    public void AddFields(ResolvedManifest manifest, AssemblyDefinition assembly)
    {
        var injector = new FieldInjector();
        var diagnostics = new DiagnosticList();
        foreach (var field in manifest.Fields.IsDefault ? [] : manifest.Fields)
        {
            try
            {
                injector.Inject(field, assembly, Oxide?.Assembly.MainModule, diagnostics);
            }
#pragma warning disable CA1031 // A field that breaks the injector is left out, as one it refuses; the hooks are replayed without it.
            catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                continue;
            }
        }
    }

    /// <summary>
    /// Reads Oxide.Core the way the engine does (<see cref="Oxide.Patcher.Models.Project.OxideCorePath"/> or <c>Oxide.Core.dll</c> in the input). When it is missing and the
    /// project has Simple, Initialize Oxide or C# hooks, which cannot be replayed without it, one warning (<see cref="DiagnosticCodes.OxideCoreUnavailable"/>) is reported.
    /// </summary>
    public static ReplayServices Create(HookApplierRegistry appliers, ResolvedProject project, IAssemblySource input, AssemblyLoader loader, IDiagnosticSink diagnostics)
    {
        var path = project.Project.OxideCorePath ?? _defaultOxideCore;
        var oxideCore = input.Exists(path) ? loader.LoadOriginal(path, null) : null;
        if (oxideCore is null && project.Manifests.SelectMany(m => m.Hooks).Any(h => h.Hook is SimpleHook or InitOxideHook or CSharpHook))
        {
            diagnostics.Report(new Diagnostic(DiagnosticCodes.OxideCoreUnavailable, Severity.Warning,
                $"Oxide.Core is not available at '{path}': Simple, Initialize Oxide and C# hooks cannot be replayed, so a legacy-index hook after one of them in its method is not counted as the engine counts it."));
        }

        var hooksById = new Dictionary<HookId, HookDefinition>();
        foreach (var hook in project.Manifests.SelectMany(m => m.Hooks))
        {
            hooksById.TryAdd(hook.Hook.Id, hook.Hook);
        }

        return new ReplayServices(appliers, oxideCore is null ? null : OxideInterface.Load(oxideCore), loader, hooksById, [.. project.Manifests.SelectMany(m => m.Modifiers)]);
    }
}
