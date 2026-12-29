using Mono.Cecil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Patching.Appliers;

/// <summary>
/// Adds <see cref="NewField"/>s to the types of an assembly as public, <c>NotSerialized</c> instance fields.
/// The engine adds the fields of every assembly before it applies any hook, so hooks can use them.
/// </summary>
/// <remarks>
/// <para>
/// A field type is written <c>Assembly|Namespace.Type</c> with simple assembly names, generic arguments in brackets
/// (<c>mscorlib|System.Collections.Generic.List[mscorlib|System.Int32]</c>). A type forwarded by a facade assembly is followed to where it lives.
/// </para>
/// <para>
/// A missing target type fails the field. A field of that name that already exists is <see cref="HookOutcome.Skipped"/> when the type is the same and
/// <see cref="HookOutcome.Failed"/> otherwise. A failed field changes nothing.
/// </para>
/// </remarks>
public sealed class FieldInjector
{
    private readonly AssemblyIndexCache _indexes = new();
    private readonly FieldTypeParser _parser;

    /// <summary>
    /// Creates an injector.
    /// </summary>
    public FieldInjector() => _parser = new FieldTypeParser(_indexes.For);

    /// <summary>
    /// Adds one field to its type.
    /// </summary>
    /// <param name="field">The field.</param>
    /// <param name="assembly">The assembly that holds the type; it must be the one the field names.</param>
    /// <param name="oxideCoreModule">The Oxide.Core module field types named <c>Oxide.Core</c> are taken from, or null when there is none (the resolver of the assembly is tried).</param>
    /// <param name="diagnostics">Receives a warning for a flagged or already added field and an error for one that cannot be added.</param>
    /// <returns>The result; never throws for a field that cannot be added.</returns>
    public FieldResult Inject(NewField field, AssemblyDefinition assembly, ModuleDefinition? oxideCoreModule, IDiagnosticSink diagnostics)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(diagnostics);

        var name = $"{field.TypeName}::{field.Name}";
        try
        {
            return Add(field, name, assembly, oxideCoreModule, diagnostics);
        }
        catch (Exception ex) when (ex is AssemblyResolutionException or ResolutionException or BadImageFormatException)
        {
            return Failed(field, name, diagnostics, DiagnosticCodes.FieldTypeUnresolved, $"an assembly or type the field needs could not be read: {ex.GetType().Name}: {ex.Message}");
        }
#pragma warning disable CA1031 // A bug in the patcher must fail this field, not the whole run; it gets its own code so it is not mistaken for bad input.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return Failed(field, name, diagnostics, DiagnosticCodes.InternalError, $"internal error while adding the field: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private FieldResult Add(NewField field, string name, AssemblyDefinition assembly, ModuleDefinition? oxideCoreModule, IDiagnosticSink diagnostics)
    {
        if (field.Flagged)
        {
            var reason = "it is flagged" + (string.IsNullOrEmpty(field.FlagReason) ? string.Empty : ": " + field.FlagReason);
            diagnostics.Report(new Diagnostic(DiagnosticCodes.FlaggedItemIgnored, Severity.Warning, $"Field '{name}' is not added, {reason}.", Assembly: field.AssemblyName));

            return new FieldResult(name, HookOutcome.Skipped, reason, field.AssemblyName);
        }

        if (string.IsNullOrEmpty(field.FieldType))
        {
            return Failed(field, name, diagnostics, DiagnosticCodes.FieldTypeUnresolved, "it has no field type.");
        }

        var target = _indexes.For(assembly).FindType(field.TypeName);
        if (target is null || !ReferenceEquals(target.Module.Assembly, assembly))
        {
            return Failed(field, name, diagnostics, DiagnosticCodes.FieldTargetTypeMissing, $"the type {field.TypeName} is not in {assembly.Name.Name}.");
        }

        if (!_parser.TryParse(field.FieldType, assembly, oxideCoreModule, out var fieldType, out var error, out _))
        {
            return Failed(field, name, diagnostics, DiagnosticCodes.FieldTypeUnresolved, error);
        }

        var imported = assembly.MainModule.ImportReference(fieldType);
        var existing = target.Fields.FirstOrDefault(f => f.Name == field.Name);
        if (existing is not null)
        {
            if (existing.FieldType.FullName == imported.FullName)
            {
                var reason = $"{target.FullName} already has a field {field.Name} of type {imported.FullName}.";
                diagnostics.Report(new Diagnostic(DiagnosticCodes.FieldAlreadyExists, Severity.Warning, $"Field '{name}' is not added again: {reason}", Assembly: field.AssemblyName));

                return new FieldResult(name, HookOutcome.Skipped, reason, field.AssemblyName);
            }

            return Failed(field, name, diagnostics, DiagnosticCodes.FieldAlreadyExists, $"{target.FullName} already has a field {field.Name} of type {existing.FieldType.FullName}, not {imported.FullName}.");
        }

        target.Fields.Add(new FieldDefinition(field.Name, FieldAttributes.Public | FieldAttributes.NotSerialized, imported));

        return new FieldResult(name, HookOutcome.Applied, null, field.AssemblyName);
    }

    private static FieldResult Failed(NewField field, string name, IDiagnosticSink diagnostics, string code, string reason)
    {
        diagnostics.Report(new Diagnostic(code, Severity.Error, $"Field '{name}': {reason}", Assembly: field.AssemblyName));

        return new FieldResult(name, HookOutcome.Failed, reason, field.AssemblyName);
    }
}
