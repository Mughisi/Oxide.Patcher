using Mono.Cecil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using FieldAttributes = Mono.Cecil.FieldAttributes;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using TypeAttributes = Mono.Cecil.TypeAttributes;

namespace Oxide.Patcher.Patching.Appliers;

/// <summary>
/// Applies <see cref="ModifierDefinition"/>s: changes the visibility of a field, method, property accessor or type, and makes a
/// field, method or property static or not, or a type static (abstract and sealed) or not.
/// </summary>
/// <remarks>
/// <para>
/// As in the legacy tool, the target is the member whose current exposure, name and parameter types equal the modifier's signature, and the length of the
/// target exposure list says whether it becomes static (one entry, or one per accessor, means instance; one more means static).
/// </para>
/// <para>
/// A target that is missing or ambiguous, or an exposure it cannot have, fails the modifier and changes nothing. A type only forwarded by the assembly counts as missing.
/// </para>
/// <para>A modifier is applied to the assembly as it is, so applying one twice fails the second time unless the exposure still matches.</para>
/// </remarks>
public sealed class ModifierApplier
{
    private readonly AssemblyIndexCache _indexes = new();

    /// <summary>
    /// Applies one modifier to an assembly.
    /// </summary>
    /// <param name="modifier">The modifier.</param>
    /// <param name="assembly">The assembly to change; it must be the one the modifier names.</param>
    /// <param name="diagnostics">Receives a warning for a flagged modifier and an error for one that cannot be applied.</param>
    /// <returns>The result; never throws for a modifier that cannot be applied.</returns>
    public ModifierResult Apply(ModifierDefinition modifier, AssemblyDefinition assembly, IDiagnosticSink diagnostics)
    {
        ArgumentNullException.ThrowIfNull(modifier);
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(diagnostics);

        if (modifier.Flagged)
        {
            var reason = "it is flagged" + (string.IsNullOrEmpty(modifier.FlagReason) ? string.Empty : ": " + modifier.FlagReason);
            diagnostics.Report(new Diagnostic(DiagnosticCodes.FlaggedItemIgnored, Severity.Warning, $"Modifier '{modifier.Name}' is ignored, {reason}.", Assembly: modifier.AssemblyName));

            return new ModifierResult(modifier.Name, HookOutcome.Skipped, reason, modifier.AssemblyName, modifier.Signature);
        }

        try
        {
            return modifier.Type switch
            {
                ModifierType.Field => ApplyToField(modifier, assembly, diagnostics),
                ModifierType.Method => ApplyToMethod(modifier, assembly, diagnostics),
                ModifierType.Property => ApplyToProperty(modifier, assembly, diagnostics),
                ModifierType.Type => ApplyToType(modifier, assembly, diagnostics),
                _ => Failed(modifier, diagnostics, DiagnosticCodes.InvalidModifier, $"the modifier type {(int)modifier.Type} is not one of field, method, property or type."),
            };
        }
        catch (AssemblyResolutionException ex)
        {
            return Failed(modifier, diagnostics, DiagnosticCodes.ReferenceResolutionFailed, $"an assembly the target needs could not be resolved: {ex.Message}");
        }
#pragma warning disable CA1031 // A bug in the patcher must fail this modifier, not the whole run; it gets its own code so it is not mistaken for bad input.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return Failed(modifier, diagnostics, DiagnosticCodes.InternalError, $"internal error while applying the modifier: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private ModifierResult ApplyToField(ModifierDefinition modifier, AssemblyDefinition assembly, IDiagnosticSink diagnostics)
    {
        if (!TryFindType(modifier, assembly, diagnostics, out var type, out var failure))
        {
            return failure;
        }

        var signature = modifier.Signature;
        var matches = type.Fields.Where(f => f.Name == signature.Name && Same([ExposureOf(f)], signature)).ToList();
        if (matches.Count != 1)
        {
            return NotUnique(modifier, diagnostics, "field", matches.Count);
        }

        var field = matches[0];
        if (modifier.TargetExposure.IsDefaultOrEmpty)
        {
            return TooShort(modifier, diagnostics, "needs one entry");
        }

        FieldAttributes? access = null;
        if (signature.Exposure[0] != modifier.TargetExposure[0])
        {
            access = FieldAccess(modifier.TargetExposure[0]);
            if (access is null)
            {
                return BadExposure(modifier, diagnostics, modifier.TargetExposure[0]);
            }
        }

        if (access is { } newAccess)
        {
            field.Attributes = (field.Attributes & ~FieldAttributes.FieldAccessMask) | newAccess;
        }

        switch (modifier.TargetExposure.Length)
        {
            case 1 when field.IsStatic:
                field.Attributes &= ~FieldAttributes.Static;
                break;

            case 2 when !field.IsStatic:
                field.Attributes |= FieldAttributes.Static;
                break;
        }

        return Applied(modifier);
    }

    private ModifierResult ApplyToMethod(ModifierDefinition modifier, AssemblyDefinition assembly, IDiagnosticSink diagnostics)
    {
        if (!TryFindType(modifier, assembly, diagnostics, out var type, out var failure))
        {
            return failure;
        }

        var signature = modifier.Signature;
        var parameters = signature.Parameters.IsDefault ? [] : signature.Parameters;
        var wanted = new MethodSignature(MethodExposure.Public, signature.FullTypeName ?? string.Empty, signature.Name, parameters);
        var matches = _indexes.For(assembly).FindMethodByNameAndParameters(type.FullName, wanted)
            .Where(m => Same([ExposureOf(m)], signature, ignoreParameters: true))
            .ToList();

        // Overloads that differ only by return type (op_Implicit) are told apart by it.
        if (matches.Count > 1)
        {
            matches = [.. matches.Where(m => m.ReturnType.FullName == signature.FullTypeName)];
        }

        if (matches.Count != 1)
        {
            return NotUnique(modifier, diagnostics, "method", matches.Count);
        }

        var method = matches[0];
        if (modifier.TargetExposure.IsDefaultOrEmpty)
        {
            return TooShort(modifier, diagnostics, "needs one entry");
        }

        MethodAttributes? access = null;
        if (signature.Exposure[0] != modifier.TargetExposure[0])
        {
            access = MethodAccess(modifier.TargetExposure[0]);
            if (access is null)
            {
                return BadExposure(modifier, diagnostics, modifier.TargetExposure[0]);
            }
        }

        if (access is { } newAccess)
        {
            method.Attributes = (method.Attributes & ~MethodAttributes.MemberAccessMask) | newAccess;
        }

        switch (modifier.TargetExposure.Length)
        {
            case 1:
                if (method.IsStatic)
                {
                    method.Attributes &= ~MethodAttributes.Static;
                }

                break;

            case 2:
                MakeStatic(method);
                break;
        }

        return Applied(modifier);
    }

    private ModifierResult ApplyToProperty(ModifierDefinition modifier, AssemblyDefinition assembly, IDiagnosticSink diagnostics)
    {
        if (!TryFindType(modifier, assembly, diagnostics, out var type, out var failure))
        {
            return failure;
        }

        var signature = modifier.Signature;
        var matches = type.Properties.Where(p => p.Name == signature.Name && Same([AccessorExposure(p.GetMethod), AccessorExposure(p.SetMethod)], signature)).ToList();
        if (matches.Count != 1)
        {
            return NotUnique(modifier, diagnostics, "property", matches.Count);
        }

        var getMethod = matches[0].GetMethod;
        var setMethod = matches[0].SetMethod;
        var target = modifier.TargetExposure;

        // The setter's entry is read when there is a setter, the getter's when there is a getter.
        var needed = setMethod is not null ? 2 : getMethod is not null ? 1 : 0;
        if (target.IsDefault || target.Length < needed)
        {
            return TooShort(modifier, diagnostics, $"needs {needed} entries for a property with {(setMethod is not null ? "a getter and a setter" : "only a getter")}");
        }

        // Both accessors are checked before either is changed.
        MethodAttributes? getAccess = null;
        if (getMethod is not null && signature.Exposure[0] != target[0])
        {
            getAccess = MethodAccess(target[0]);
            if (getAccess is null)
            {
                return BadExposure(modifier, diagnostics, target[0]);
            }
        }

        MethodAttributes? setAccess = null;
        if (setMethod is not null && signature.Exposure[1] != target[1])
        {
            setAccess = MethodAccess(target[1]);
            if (setAccess is null)
            {
                return BadExposure(modifier, diagnostics, target[1]);
            }
        }

        if (getAccess is { } newGetAccess)
        {
            getMethod!.Attributes = (getMethod.Attributes & ~MethodAttributes.MemberAccessMask) | newGetAccess;
        }

        if (setAccess is { } newSetAccess)
        {
            setMethod!.Attributes = (setMethod.Attributes & ~MethodAttributes.MemberAccessMask) | newSetAccess;
        }

        switch (target.Length)
        {
            case 1:
                MakeInstance(getMethod);
                MakeInstance(setMethod);
                break;

            case 2:
                if (getMethod is not null && setMethod is null)
                {
                    MakeStatic(getMethod);
                }

                break;

            case 3:
                MakeStatic(getMethod);
                MakeStatic(setMethod);
                break;
        }

        return Applied(modifier);
    }

    private ModifierResult ApplyToType(ModifierDefinition modifier, AssemblyDefinition assembly, IDiagnosticSink diagnostics)
    {
        if (!TryFindType(modifier, assembly, diagnostics, out var type, out var failure))
        {
            return failure;
        }

        if (modifier.Signature.Exposure.IsDefaultOrEmpty || modifier.TargetExposure.IsDefaultOrEmpty)
        {
            return TooShort(modifier, diagnostics, "needs one entry in both the signature and the target exposure");
        }

        TypeAttributes? access = null;
        if (modifier.Signature.Exposure[0] != modifier.TargetExposure[0])
        {
            access = TypeAccess(modifier.TargetExposure[0], type.IsNested);
            if (access is null)
            {
                return BadExposure(modifier, diagnostics, modifier.TargetExposure[0]);
            }
        }

        if (access is { } newAccess)
        {
            type.Attributes = (type.Attributes & ~TypeAttributes.VisibilityMask) | newAccess;
        }

        switch (modifier.TargetExposure.Length)
        {
            case 1:
                if (type.IsAbstract && type.IsSealed)
                {
                    type.Attributes &= ~(TypeAttributes.Abstract | TypeAttributes.Sealed);
                }

                break;

            case 2:
                if (!type.IsAbstract && !type.IsSealed)
                {
                    type.Attributes |= TypeAttributes.Abstract | TypeAttributes.Sealed;
                }

                break;
        }

        return Applied(modifier);
    }

    private static void MakeInstance(MethodDefinition? accessor)
    {
        if (accessor is { IsStatic: true })
        {
            accessor.Attributes &= ~MethodAttributes.Static;
        }
    }

    /// <summary>
    /// Makes a method static and clears <c>HasThis</c> (<c>ExplicitThis</c> is left alone): a static method with <c>HasThis</c> is invalid and ILVerify does not detect it.
    /// </summary>
    private static void MakeStatic(MethodDefinition? method)
    {
        if (method is { IsStatic: false })
        {
            method.Attributes |= MethodAttributes.Static;
        }

        if (method is { HasThis: true })
        {
            method.HasThis = false;
        }
    }

    // The visibility a target exposure asks for, or null when it names none (Static, Null). A type is only ever public or private.
    private static FieldAttributes? FieldAccess(Exposure exposure) => exposure switch
    {
        Exposure.Private => FieldAttributes.Private,
        Exposure.Protected => FieldAttributes.Family,
        Exposure.Public => FieldAttributes.Public,
        Exposure.Internal => FieldAttributes.Assembly,
        _ => null,
    };

    private static MethodAttributes? MethodAccess(Exposure exposure) => exposure switch
    {
        Exposure.Private => MethodAttributes.Private,
        Exposure.Protected => MethodAttributes.Family,
        Exposure.Public => MethodAttributes.Public,
        Exposure.Internal => MethodAttributes.Assembly,
        _ => null,
    };

    private static TypeAttributes? TypeAccess(Exposure exposure, bool nested) => exposure switch
    {
        Exposure.Private => nested ? TypeAttributes.NestedPrivate : TypeAttributes.NotPublic,
        Exposure.Public => nested ? TypeAttributes.NestedPublic : TypeAttributes.Public,
        _ => null,
    };

    // Port of Utility.GetModifierSignature: how the exposure of a field or method is written in a signature.
    internal static Exposure ExposureOf(FieldDefinition field) =>
        field.IsPublic ? Exposure.Public
        : field.IsPrivate ? Exposure.Private
        : field.IsFamilyOrAssembly || field.IsFamily ? Exposure.Protected
        : Exposure.Internal;

    internal static Exposure ExposureOf(MethodDefinition method) =>
        method.IsPublic ? Exposure.Public
        : method.IsPrivate ? Exposure.Private
        : method.IsFamilyOrAssembly || method.IsFamily ? Exposure.Protected
        : Exposure.Internal;

    // A property's accessor that is neither public, private nor protected is recorded as Protected too; no accessor is Null.
    internal static Exposure AccessorExposure(MethodDefinition? accessor) =>
        accessor is null ? Exposure.Null
        : accessor.IsPublic ? Exposure.Public
        : accessor.IsPrivate ? Exposure.Private
        : Exposure.Protected;

    /// <summary>
    /// Compares a member with the signature of a modifier: exposure list, name (checked by the caller) and parameter list; the type is not compared.
    /// </summary>
    internal static bool Same(Exposure[] actual, ModifierSignature signature, bool ignoreParameters = false)
    {
        var recorded = signature.Exposure;
        if (recorded.IsDefault || recorded.Length != actual.Length)
        {
            return false;
        }

        for (var i = 0; i < actual.Length; i++)
        {
            if (recorded[i] != actual[i])
            {
                return false;
            }
        }

        // Fields, properties and types have no parameters.
        return ignoreParameters || signature.Parameters.IsDefaultOrEmpty;
    }

    /// <summary>
    /// Finds the type of a modifier. A type the assembly only forwards to another assembly is not found.
    /// </summary>
    private bool TryFindType(ModifierDefinition modifier, AssemblyDefinition assembly, IDiagnosticSink diagnostics, out TypeDefinition type, out ModifierResult failure)
    {
        var found = _indexes.For(assembly).FindType(modifier.TypeName);
        if (found is null || !ReferenceEquals(found.Module.Assembly, assembly))
        {
            type = null!;
            failure = Failed(modifier, diagnostics, DiagnosticCodes.ModifierTargetMissing, $"the type {modifier.TypeName} is not in {assembly.Name.Name}.");

            return false;
        }

        type = found;
        failure = null!;

        return true;
    }

    private static ModifierResult NotUnique(ModifierDefinition modifier, IDiagnosticSink diagnostics, string kind, int count) =>
        Failed(
            modifier,
            diagnostics,
            DiagnosticCodes.ModifierTargetMissing,
            count == 0
                ? $"{modifier.TypeName} has no {kind} {modifier.Signature.Name} with the recorded exposure and parameters."
                : $"{count} {kind}s of {modifier.TypeName} match {modifier.Signature.Name}, so the target is not unique.");

    private static ModifierResult TooShort(ModifierDefinition modifier, IDiagnosticSink diagnostics, string what) =>
        Failed(modifier, diagnostics, DiagnosticCodes.InvalidModifierExposure, $"the exposure list is too short, a {modifier.Type.ToString().ToLowerInvariant()} modifier {what}.");

    private static ModifierResult BadExposure(ModifierDefinition modifier, IDiagnosticSink diagnostics, Exposure exposure) =>
        Failed(modifier, diagnostics, DiagnosticCodes.InvalidModifierExposure, $"the target exposure {exposure} is not a visibility a {modifier.Type.ToString().ToLowerInvariant()} can have.");

    private static ModifierResult Applied(ModifierDefinition modifier) => new(modifier.Name, HookOutcome.Applied, null, modifier.AssemblyName, modifier.Signature);

    private static ModifierResult Failed(ModifierDefinition modifier, IDiagnosticSink diagnostics, string code, string reason)
    {
        diagnostics.Report(new Diagnostic(code, Severity.Error, $"Modifier '{modifier.Name}': {reason}", Assembly: modifier.AssemblyName));

        return new ModifierResult(modifier.Name, HookOutcome.Failed, reason, modifier.AssemblyName, modifier.Signature);
    }
}
