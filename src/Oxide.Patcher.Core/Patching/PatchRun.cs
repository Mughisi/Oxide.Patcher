using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Patching;

/// <summary>
/// One run of <see cref="PatchEngine.PatchAsync"/>: the state of the run and the stages as small methods, in the order of the legacy
/// <c>Patcher.Patch</c>. The hook stage is in <c>PatchRun.Hooks.cs</c>, writing in <c>PatchRun.Output.cs</c>, the preview of one method in <c>PatchRun.Preview.cs</c>.
/// </summary>
internal sealed partial class PatchRun
{
    private const string _defaultOxideCore = "Oxide.Core.dll";

    private readonly PatchRunServices _services;
    private readonly ResolvedProject _project;
    private readonly PatchOptions _options;
    private readonly IAssemblySource _input;
    private readonly IAssemblySink _output;
    private readonly IProgress<PatchProgress>? _progress;
    private readonly CancellationToken _ct;

    private readonly DiagnosticList _diagnostics = new();
    private readonly PendingOriginals _originals = new();
    private readonly List<HookResult> _hookResults = [];
    private readonly List<ModifierResult> _modifierResults = [];
    private readonly List<FieldResult> _fieldResults = [];
    private readonly Dictionary<HookId, HookDefinition> _hooksById = [];
    private readonly AssemblyLoader _loader;
    private readonly IReadOnlyList<ModifierDefinition> _modifiers;
    private readonly int _hooksTotal;
    private OxideInterface? _oxide;
    private int _hooksDone;
    private int _otherProblems;
    private ImmutableArray<StaleOriginal> _staleOriginals = [];
    private bool _writeRefused;

    public PatchRun(PatchRunServices services, ResolvedProject project, PatchOptions options, IAssemblySource input, IAssemblySink output,
        IProgress<PatchProgress>? progress, CancellationToken ct, PreviewScope? preview = null)
    {
        _services = services;
        _project = project;
        _options = options;
        _input = input;
        _output = output;
        _progress = progress;
        _ct = ct;
        _preview = preview;
        _loader = new AssemblyLoader(input, _diagnostics, deferStaleCheck: true);
        _modifiers = preview is not null ? preview.Modifiers : options.ApplyModifiers ? [.. project.Manifests.SelectMany(m => m.Modifiers)] : [];
        foreach (var manifest in project.Manifests)
        {
            foreach (var resolved in manifest.Hooks)
            {
                _hooksById.TryAdd(resolved.Hook.Id, resolved.Hook);
            }

            _hooksTotal += manifest.Hooks.Length;
        }
    }

    private ILogger Logger => _services.Logger;

    private ImmutableArray<ResolvedManifest> Manifests => _project.Manifests;

    /// <summary>
    /// Runs every stage and returns the report.
    /// </summary>
    public PatchReport Execute()
    {
        if (!TryGetOutputFolder(out var outputFolder))
        {
            return Report([]);
        }

        LoadOxideCore();
        var assemblies = LoadAssemblies();
        InjectFields(assemblies);

        for (var i = 0; i < Manifests.Length; i++)
        {
            _ct.ThrowIfCancellationRequested();

            var manifest = Manifests[i];
            if (assemblies[i].Assembly is not { } assembly)
            {
                FailUnusable(manifest, assemblies[i].Problem!);
                continue;
            }

            WeaveHooks(manifest, assembly, new AssemblyIndex(assembly), i);
            ApplyModifiers(manifest, assembly, i);
        }

        var outputs = Serialize(assemblies, outputFolder);
        if (outputs is not null)
        {
            outputs = VerifyHookedMethods(assemblies, outputs, outputFolder);
        }
        else if (_options.Verify)
        {
            const string notRun = "ILVerify did not run, so no method was checked: a patched assembly could not be serialised.";
            Report(DiagnosticCodes.MethodNotVerified, Severity.Warning, notRun);
            PatchEngineLog.Warning(Logger, notRun);
        }

        _ct.ThrowIfCancellationRequested();

        CheckStaleOriginals(outputs, outputFolder);
        var written = outputs is null || _options.DryRun || _writeRefused ? [] : Commit(outputs);
        var report = Report(written);
        var applied = _hookResults.Count(h => h.Outcome == HookOutcome.Applied);
        PatchEngineLog.Finished(Logger, applied, _hooksTotal, report.Problems, report.Warnings);

        return report;
    }

    private PatchReport Report(ImmutableArray<string> written) =>
        new([.. _hookResults], [.. _diagnostics.Items])
        {
            Modifiers = [.. _modifierResults],
            Fields = [.. _fieldResults],
            OtherProblems = _otherProblems,
            WrittenFiles = written,
            StaleOriginals = _staleOriginals,
            WriteRefused = _writeRefused,
            Verification = _verification,
        };

    /// <summary>
    /// The folder prefix the patched assemblies are written under: empty in place, or the normalised subdirectory and a slash.
    /// </summary>
    private bool TryGetOutputFolder(out string folder)
    {
        folder = string.Empty;
        if (_options.OutputSubdirectory is not { } subdirectory)
        {
            return true;
        }

        if (AssemblyPath.TryNormalize(subdirectory, out var normalized))
        {
            folder = normalized + "/";

            return true;
        }

        _otherProblems++;
        Report(DiagnosticCodes.InvalidOutputSubdirectory, Severity.Error,
            $"The output subdirectory '{subdirectory}' is not a relative folder inside the output location; nothing was patched or written.");

        return false;
    }

    /// <summary>
    /// Reads Oxide.Core once: <see cref="Project.OxideCorePath"/> relative to the input, or <c>Oxide.Core.dll</c>.
    /// </summary>
    private void LoadOxideCore()
    {
        var path = _project.Project.OxideCorePath ?? _defaultOxideCore;
        if (!_input.Exists(path))
        {
            Report(DiagnosticCodes.OxideCoreUnavailable, Severity.Warning,
                $"Oxide.Core was not found at '{path}'; Simple, Initialize Oxide and C# hooks cannot be applied, Modify hooks still are.");

            return;
        }

        if (_loader.LoadOriginal(path, null) is { } oxideCore)
        {
            _oxide = OxideInterface.Load(oxideCore);
        }
    }

    /// <summary>
    /// Loads the pristine copy of every manifest assembly, in manifest order.
    /// </summary>
    private LoadedAssembly[] LoadAssemblies()
    {
        // In place, a missing _Original copy is made; it is held back and written only with the output.
        var originalsSink = _options.DryRun || _options.OutputSubdirectory is not null ? null : _originals;
        var loaded = new LoadedAssembly[Manifests.Length];
        for (var i = 0; i < Manifests.Length; i++)
        {
            _ct.ThrowIfCancellationRequested();

            Progress(PatchEngine.LoadingStage, i + 1, Manifests.Length);
            var name = Manifests[i].AssemblyName;
            var before = _diagnostics.Items.Count;
            var assembly = _loader.LoadOriginal(name, originalsSink);
            if (assembly is not null)
            {
                PatchEngineLog.AssemblyLoaded(Logger, name);
                loaded[i] = new LoadedAssembly(assembly, null);
                continue;
            }

            var problem = _loader.IsSuspect(name)
                ? $"'{name}' already contains Oxide calls and has no pristine copy to start from, so it is not patched ({DiagnosticCodes.AssemblyAlreadyPatched})."
                : $"The assembly '{name}' could not be loaded: " + (_diagnostics.Items.Skip(before).FirstOrDefault()?.Message ?? "unknown reason.");
            PatchEngineLog.AssemblyUnusable(Logger, name, problem);
            loaded[i] = new LoadedAssembly(null, problem);
        }

        return loaded;
    }

    /// <summary>
    /// Adds the new fields of every assembly before any hook runs.
    /// </summary>
    private void InjectFields(LoadedAssembly[] assemblies)
    {
        var oxideCoreModule = _oxide?.Assembly.MainModule;
        for (var i = 0; i < Manifests.Length; i++)
        {
            _ct.ThrowIfCancellationRequested();

            Progress(PatchEngine.FieldsStage, i + 1, Manifests.Length);
            foreach (var field in Manifests[i].Fields)
            {
                var name = $"{field.TypeName}::{field.Name}";
                var result = assemblies[i].Assembly is { } assembly
                    ? Guard(() => _services.Fields.Inject(field, assembly, oxideCoreModule, _diagnostics), reason => new FieldResult(name, HookOutcome.Failed, reason, field.AssemblyName), field.AssemblyName)
                    : new FieldResult(name, HookOutcome.Failed, assemblies[i].Problem, field.AssemblyName);
                _fieldResults.Add(result);
                PatchEngineLog.Field(Logger, result.Outcome, name, Manifests[i].AssemblyName, result.Reason);
            }
        }
    }

    /// <summary>
    /// Applies the modifiers of one assembly, after its hooks; none when the options leave them out.
    /// </summary>
    private void ApplyModifiers(ResolvedManifest manifest, AssemblyDefinition assembly, int position)
    {
        if (!_options.ApplyModifiers)
        {
            return;
        }

        Progress(PatchEngine.ModifiersStage, position + 1, Manifests.Length);
        foreach (var modifier in manifest.Modifiers)
        {
            var result = Guard(() => _services.Modifiers.Apply(modifier, assembly, _diagnostics), reason => new ModifierResult(modifier.Name, HookOutcome.Failed, reason), modifier.AssemblyName);
            AddModifierResult(modifier, result);
        }
    }

    /// <summary>
    /// Fails every hook and modifier of an assembly that could not be used (its new fields were failed in the first pass).
    /// </summary>
    private void FailUnusable(ResolvedManifest manifest, string problem)
    {
        var results = new HookResult?[manifest.Hooks.Length];
        for (var i = 0; i < results.Length; i++)
        {
            var hook = manifest.Hooks[i].Hook;
            RecordHook(results, i, hook, new HookResult(hook.Id, hook.Name, HookOutcome.Failed, problem));
        }

        _hookResults.AddRange(results!);

        if (_options.ApplyModifiers)
        {
            foreach (var modifier in manifest.Modifiers)
            {
                AddModifierResult(modifier, new ModifierResult(modifier.Name, HookOutcome.Failed, problem));
            }
        }
    }

    private void AddModifierResult(ModifierDefinition modifier, ModifierResult result)
    {
        result = result with { AssemblyName = result.AssemblyName ?? modifier.AssemblyName, Signature = result.Signature ?? modifier.Signature };
        _modifierResults.Add(result);
        PatchEngineLog.Modifier(Logger, result.Outcome, result.Name, result.Reason);
    }

    /// <summary>
    /// The failure boundary of one modifier or field: an exception (a bug, since both report expected failures as results) becomes a failed
    /// result with an <see cref="DiagnosticCodes.InternalError"/> diagnostic, and the run goes on.
    /// </summary>
    private T Guard<T>(Func<T> apply, Func<string, T> failed, string assemblyName)
    {
        try
        {
            return apply();
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A bug in one item must fail that item, not the run.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            var reason = $"Internal error: {ex.GetType().Name}: {ex.Message}";
            _diagnostics.Report(new Diagnostic(DiagnosticCodes.InternalError, Severity.Error, reason, Assembly: assemblyName));

            return failed(reason);
        }
    }

    private void Progress(string stage, int done, int total, HookResult? hook = null) => _progress?.Report(new PatchProgress(stage, done, total) { Hook = hook });

    private void Report(string code, Severity severity, string message, HookId? hook = null, string? assembly = null) =>
        _diagnostics.Report(new Diagnostic(code, severity, message, hook, assembly));

    /// <summary>
    /// A manifest's assembly, or why there is none.
    /// </summary>
    private readonly record struct LoadedAssembly(AssemblyDefinition? Assembly, string? Problem);
}
