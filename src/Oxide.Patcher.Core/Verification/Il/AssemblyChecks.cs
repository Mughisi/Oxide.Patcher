using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.Verification.Il;

/// <summary>
/// The checks of one manifest against its pristine assembly; created per manifest by <see cref="ProjectVerifier"/>.
/// </summary>
internal sealed class AssemblyChecks(
    ResolvedManifest manifest,
    IDiagnosticSink diagnostics,
    List<FlaggedItem> flagged,
    FieldTypeParser fieldTypes,
    Func<ModuleDefinition?> oxideCore,
    CancellationToken ct)
{
    /// <summary>
    /// What a check found: why the item is flagged, and for a changed body the hash the method has now.
    /// </summary>
    private readonly record struct Finding(FlagKind Kind, string Text, string? CurrentHash = null);

    private const string _oxideCoreName = "Oxide.Core";

    private readonly Dictionary<MethodDefinition, string> _hashes = [];

    /// <summary>
    /// Gets how many new fields of an Oxide.Core type could not be judged because Oxide.Core is not in the input folder.
    /// </summary>
    public int UnjudgedFields { get; private set; }

    /// <summary>
    /// Flags every hook, modifier and new field of the manifest with the same reason (the assembly is not there).
    /// </summary>
    public void FlagAll(FlagKind kind, string text)
    {
        foreach (var resolved in manifest.Hooks.Where(static h => !h.Hook.Disabled))
        {
            flagged.Add(new FlaggedItem(FlaggedItemKinds.Hook, resolved.Hook.Name, resolved.Hook.AssemblyName, kind, text, Hook: resolved.Hook.Id));
        }

        foreach (var modifier in manifest.Modifiers)
        {
            flagged.Add(new FlaggedItem(FlaggedItemKinds.Modifier, modifier.Name, modifier.AssemblyName, kind, text, Modifier: modifier.Signature));
        }

        foreach (var field in manifest.Fields)
        {
            flagged.Add(new FlaggedItem(FlaggedItemKinds.Field, FieldName(field), field.AssemblyName, kind, text));
        }
    }

    /// <summary>
    /// Checks the hooks, then the modifiers, then the new fields, in the manifest's order.
    /// </summary>
    public void Run(AssemblyDefinition assembly, AssemblyIndex index)
    {
        CheckHooks(index);
        foreach (var modifier in manifest.Modifiers)
        {
            ct.ThrowIfCancellationRequested();

            AddIfFlagged(FlaggedItemKinds.Modifier, modifier.Name, modifier.AssemblyName, () => CheckModifier(modifier, assembly, index), modifier: modifier.Signature);
        }

        foreach (var field in manifest.Fields)
        {
            ct.ThrowIfCancellationRequested();

            AddIfFlagged(FlaggedItemKinds.Field, FieldName(field), field.AssemblyName, () => CheckField(field, assembly, index));
        }
    }

    private static string FieldName(NewField field) => $"{field.TypeName}::{field.Name}";

    private static string Describe(MethodSignature signature, string typeName) =>
        $"{typeName}::{signature.Name}({string.Join(", ", signature.Parameters)})";

    /// <summary>
    /// Runs a check; a Cecil read that throws on corrupt metadata is reported and the item is left unflagged.
    /// </summary>
    private void AddIfFlagged(string itemKind, string name, string assemblyName, Func<Finding?> check, HookId? hook = null, ModifierSignature? modifier = null)
    {
        try
        {
            if (check() is { } finding)
            {
                flagged.Add(new FlaggedItem(itemKind, name, assemblyName, finding.Kind, finding.Text, hook, modifier, finding.CurrentHash));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // Cecil reads lazily and corrupt metadata can throw any type: the item is reported unverified, the run goes on.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            diagnostics.Report(new Diagnostic(
                DiagnosticCodes.MethodBodyUnreadable,
                Severity.Error,
                $"{itemKind} '{name}' could not be verified, its target could not be read: {ex.GetType().Name}: {ex.Message}",
                hook,
                assemblyName));
        }
    }

    private void CheckHooks(AssemblyIndex index)
    {
        var newlyFlagged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resolved in manifest.Hooks)
        {
            ct.ThrowIfCancellationRequested();

            var hook = resolved.Hook;
            if (hook.Disabled)
            {
                continue;
            }

            var before = flagged.Count;
            AddIfFlagged(FlaggedItemKinds.Hook, hook.Name, hook.AssemblyName, () => CheckHook(hook, index), hook.Id);
            if (flagged.Count > before)
            {
                newlyFlagged.Add(hook.Name);
            }
        }

        ReportClonesOfFlaggedBases(newlyFlagged);
    }

    private Finding? CheckHook(HookDefinition hook, AssemblyIndex index)
    {
        var type = index.FindType(hook.TypeName);
        if (type is null)
        {
            return new Finding(FlagKind.TypeRemoved, $"Referenced type no longer exists: {hook.TypeName}.");
        }

        var method = index.FindMethod(hook.TypeName, hook.Signature);
        if (method is null)
        {
            return MethodNotFound(hook, type, index);
        }

        var current = MethodSignatures.Of(method);
        if (current.ReturnType != hook.Signature.ReturnType)
        {
            diagnostics.Report(new Diagnostic(
                DiagnosticCodes.HookReturnTypeChanged,
                Severity.Info,
                $"Hook '{hook.Name}': {Describe(hook.Signature, hook.TypeName)} is stored with return type {hook.Signature.ReturnType}, the method returns {current.ReturnType}. It still resolves by exposure, name and parameters and is not flagged.",
                hook.Id,
                hook.AssemblyName));
        }

        if (string.IsNullOrEmpty(hook.MsilHash))
        {
            // Nothing to compare with: the hook is never flagged for a changed body. Say so, so that it does not pass for verified.
            diagnostics.Report(new Diagnostic(
                DiagnosticCodes.HookWithoutHash,
                Severity.Info,
                $"Hook '{hook.Name}' has no stored body hash, so its method body was not checked.",
                hook.Id,
                hook.AssemblyName));

            return null;
        }

        if (!method.HasBody)
        {
            return new Finding(FlagKind.BodyChanged, "Referenced method has changed: it has no body any more.");
        }

        if (!_hashes.TryGetValue(method, out var hash))
        {
            _hashes[method] = hash = MethodHasher.Hash(method);
        }

        return hash == hook.MsilHash ? null : new Finding(FlagKind.BodyChanged, "Referenced method has changed.", hash);
    }

    /// <summary>
    /// Tells a removed method from one whose signature changed, and says what is there now.
    /// </summary>
    private static Finding? MethodNotFound(HookDefinition hook, TypeDefinition type, AssemblyIndex index)
    {
        var wanted = Describe(hook.Signature, hook.TypeName);
        var named = type.Methods.Where(m => m.Name == hook.Signature.Name).ToList();
        if (named.Count == 0)
        {
            return new Finding(FlagKind.MethodRemoved, $"Referenced method no longer exists: {wanted}.");
        }

        var sameParameters = index.FindMethodByNameAndParameters(hook.TypeName, hook.Signature);
        if (sameParameters.Count > 1 && sameParameters.Any(m => MethodSignatures.Of(m).Exposure == hook.Signature.Exposure))
        {
            return new Finding(FlagKind.SignatureChanged, $"Referenced method's signature has changed: {sameParameters.Count} methods now match {wanted}.");
        }

        if (sameParameters.Count > 0)
        {
            var exposures = string.Join(", ", sameParameters.Select(m => MethodSignatures.Of(m).Exposure.ToString().ToLowerInvariant()));

            return new Finding(FlagKind.SignatureChanged, $"Referenced method's signature has changed: {wanted} is now {exposures}, it was {hook.Signature.Exposure.ToString().ToLowerInvariant()}.");
        }

        var overloads = string.Join("; ", named.Select(m => $"{m.Name}({string.Join(", ", m.Parameters.Select(p => p.ParameterType.FullName))})"));

        return new Finding(FlagKind.SignatureChanged, $"Referenced method's signature has changed: no {wanted}; the type now has {overloads}.");
    }

    /// <summary>
    /// A clone of a flagged base is skipped by the patch engine; say so, as the engine would, without flagging the clone.
    /// </summary>
    private void ReportClonesOfFlaggedBases(HashSet<string> newlyFlagged)
    {
        var byName = new Dictionary<string, HookDefinition>(StringComparer.Ordinal);
        foreach (var resolved in manifest.Hooks)
        {
            byName.TryAdd(resolved.Hook.Name, resolved.Hook);
        }

        bool IsFlagged(HookDefinition hook) => hook.Flagged || newlyFlagged.Contains(hook.Name);

        foreach (var resolved in manifest.Hooks)
        {
            var hook = resolved.Hook;
            if (hook.Disabled || IsFlagged(hook))
            {
                continue;
            }

            var visited = new HashSet<string>(StringComparer.Ordinal) { hook.Name };
            var current = hook;
            while (current.BaseHookName is { } baseName && byName.TryGetValue(baseName, out var next) && visited.Add(baseName))
            {
                current = next;
                if (IsFlagged(current))
                {
                    diagnostics.Report(new Diagnostic(
                        DiagnosticCodes.HookBaseFlagged,
                        Severity.Warning,
                        $"Hook '{hook.Name}' builds on the flagged hook '{current.Name}', so it is skipped when patching until the base hook is fixed.",
                        hook.Id,
                        hook.AssemblyName));
                    break;
                }
            }
        }
    }

    private static Finding? CheckModifier(ModifierDefinition modifier, AssemblyDefinition assembly, AssemblyIndex index)
    {
        var type = index.FindType(modifier.TypeName);
        if (type is null || !ReferenceEquals(type.Module.Assembly, assembly))
        {
            return new Finding(FlagKind.TypeRemoved, $"Altered modifier: the type {modifier.TypeName} no longer exists.");
        }

        var signature = modifier.Signature;
        switch (modifier.Type)
        {
            case ModifierType.Field:
                {
                    var named = type.Fields.Where(f => f.Name == signature.Name).ToList();
                    var matches = named.Count(f => ModifierApplier.Same([ModifierApplier.ExposureOf(f)], signature));

                    return Verdict(modifier, "field", named.Count, matches);
                }

            case ModifierType.Property:
                {
                    var named = type.Properties.Where(p => p.Name == signature.Name).ToList();
                    var matches = named.Count(p => ModifierApplier.Same([ModifierApplier.AccessorExposure(p.GetMethod), ModifierApplier.AccessorExposure(p.SetMethod)], signature));

                    return Verdict(modifier, "property", named.Count, matches);
                }

            case ModifierType.Method:
                {
                    var named = type.Methods.Where(m => m.Name == signature.Name).ToList();
                    var wanted = new MethodSignature(MethodExposure.Public, signature.FullTypeName ?? string.Empty, signature.Name, signature.Parameters.IsDefault ? [] : signature.Parameters);
                    var candidates = index.FindMethodByNameAndParameters(type.FullName, wanted)
                        .Where(m => ModifierApplier.Same([ModifierApplier.ExposureOf(m)], signature, ignoreParameters: true))
                        .ToList();

                    // Overloads that differ only by return type (op_Implicit) are told apart by it, as the applier does.
                    var matches = candidates.Count > 1 ? candidates.Count(m => m.ReturnType.FullName == signature.FullTypeName) : candidates.Count;

                    return Verdict(modifier, "method", named.Count, matches);
                }

            default:
                return null; // a Type modifier needs nothing but its type, which exists
        }
    }

    private static Finding? Verdict(ModifierDefinition modifier, string kind, int named, int matches)
    {
        if (matches == 1)
        {
            return null;
        }

        // There is no FlagKind for a removed field or property; a method that is gone is MethodRemoved, every other change is SignatureChanged.
        if (named == 0)
        {
            return new Finding(kind == "method" ? FlagKind.MethodRemoved : FlagKind.SignatureChanged, $"Altered modifier: the {kind} {modifier.Signature.Name} no longer exists on {modifier.TypeName}.");
        }

        return new Finding(
            FlagKind.SignatureChanged,
            matches == 0
                ? $"Altered modifier: the {kind} {modifier.Signature.Name} of {modifier.TypeName} no longer has the recorded exposure or parameters."
                : $"Altered modifier: {matches} {kind}s of {modifier.TypeName} now match {modifier.Signature.Name}.");
    }

    private Finding? CheckField(NewField field, AssemblyDefinition assembly, AssemblyIndex index)
    {
        var type = index.FindType(field.TypeName);
        if (type is null || !ReferenceEquals(type.Module.Assembly, assembly))
        {
            return new Finding(FlagKind.TypeRemoved, $"Target field is no longer valid: the type {field.TypeName} no longer exists.");
        }

        if (type.Fields.Any(f => f.Name == field.Name))
        {
            return new Finding(FlagKind.SignatureChanged, $"Target field is no longer valid: {field.TypeName} already has a field named {field.Name}.");
        }

        // An empty type is accepted here (the injector fails it when patching); a type that is written but does not resolve any more is flagged.
        if (string.IsNullOrEmpty(field.FieldType))
        {
            return null;
        }

        var core = oxideCore();
        if (fieldTypes.TryParse(field.FieldType, assembly, core, out _, out var error, out var missingAssembly))
        {
            return null;
        }

        // Oxide.Core is not part of the game folder; without it a field of one of its types cannot be judged.
        if (core is null && string.Equals(missingAssembly, _oxideCoreName, StringComparison.OrdinalIgnoreCase))
        {
            UnjudgedFields++;

            return null;
        }

        return new Finding(FlagKind.SignatureChanged, $"Target field is no longer valid: its type {field.FieldType} cannot be resolved: {error}");
    }
}
