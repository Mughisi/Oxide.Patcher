using Mono.Cecil;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;

namespace Oxide.Patcher.Patching.Weaving;

/// <summary>
/// Whether the code of a method may use a member, by the accessibility rules of the runtime and ILVerify (including <c>InternalsVisibleTo</c>).
/// Visibility that a modifier of the run gives a member counts, applied or not. Type visibility is not looked at.
/// </summary>
/// <param name="method">The method whose code uses the member.</param>
/// <param name="modifiers">The modifiers the run applies.</param>
internal sealed class MemberAccess(MethodDefinition method, IReadOnlyList<ModifierDefinition> modifiers)
{
    private const string _internalsVisibleTo = "System.Runtime.CompilerServices.InternalsVisibleToAttribute";

    // A longer chain of base or enclosing types is corrupt metadata (a cycle).
    private const int _maxDepth = 256;

    /// <summary>
    /// Whether the method may use a field, a method or the getter of a property.
    /// </summary>
    /// <param name="member">A <see cref="FieldDefinition"/>, a <see cref="MethodDefinition"/> or a <see cref="PropertyDefinition"/> with a getter.</param>
    /// <param name="receiver">The type of the instance the member is used on.</param>
    public bool Allows(IMemberDefinition member, TypeDefinition receiver)
    {
        var (access, isStatic) = member switch
        {
            FieldDefinition field => (Modified(ModifierType.Field, field, [ModifierApplier.ExposureOf(field)]) ?? (MethodAttributes)(field.Attributes & FieldAttributes.FieldAccessMask), field.IsStatic),
            PropertyDefinition property => (PropertyAccess(property), property.GetMethod.IsStatic),
            MethodDefinition called => (MethodAccess(called), called.IsStatic),
            _ => (MethodAttributes.Public, false),
        };
        var declaring = member.DeclaringType;

        return access switch
        {
            MethodAttributes.Public => true,
            MethodAttributes.Private => Enclosing().Any(type => Same(type, declaring)),
            MethodAttributes.Assembly => SameOrFriendAssembly(declaring),
            MethodAttributes.Family => Family(declaring, receiver, isStatic),
            MethodAttributes.FamORAssem => SameOrFriendAssembly(declaring) || Family(declaring, receiver, isStatic),
            MethodAttributes.FamANDAssem => SameOrFriendAssembly(declaring) && Family(declaring, receiver, isStatic),
            _ => Same(method.DeclaringType.Module, declaring.Module),
        };
    }

    private MethodAttributes MethodAccess(MethodDefinition called) =>
        (called.Parameters.Count == 0 ? Modified(ModifierType.Method, called, [ModifierApplier.ExposureOf(called)]) : null)
        ?? called.Attributes & MethodAttributes.MemberAccessMask;

    private MethodAttributes PropertyAccess(PropertyDefinition property) =>
        Modified(ModifierType.Property, property, [ModifierApplier.AccessorExposure(property.GetMethod), ModifierApplier.AccessorExposure(property.SetMethod)])
        ?? MethodAccess(property.GetMethod);

    /// <summary>
    /// The visibility a modifier of the run gives the member, or null when none changes it.
    /// </summary>
    private MethodAttributes? Modified(ModifierType kind, IMemberDefinition member, Exposure[] actual)
    {
        foreach (var modifier in modifiers)
        {
            if (modifier.Type != kind || modifier.Flagged || modifier.Signature.Name != member.Name || modifier.TargetExposure.IsDefaultOrEmpty
                || modifier.TypeName != member.DeclaringType.FullName
                || !string.Equals(Path.GetFileNameWithoutExtension(modifier.AssemblyName), member.DeclaringType.Module.Assembly?.Name.Name, StringComparison.OrdinalIgnoreCase)
                || !ModifierApplier.Same(actual, modifier.Signature)
                || modifier.Signature.Exposure[0] == modifier.TargetExposure[0])
            {
                continue;
            }

            return modifier.TargetExposure[0] switch
            {
                Exposure.Public => MethodAttributes.Public,
                Exposure.Private => MethodAttributes.Private,
                Exposure.Protected => MethodAttributes.Family,
                Exposure.Internal => MethodAttributes.Assembly,
                _ => null,
            };
        }

        return null;
    }

    /// <summary>
    /// The type of the method and every type it is nested in: each may use what it may use itself.
    /// </summary>
    private IEnumerable<TypeDefinition> Enclosing()
    {
        var type = method.DeclaringType;
        for (var i = 0; type is not null && i < _maxDepth; i++, type = type.DeclaringType)
        {
            yield return type;
        }
    }

    private bool Family(TypeDefinition declaring, TypeDefinition receiver, bool isStatic) =>
        Enclosing().Any(type => DerivesFrom(type, declaring) && (isStatic || DerivesFrom(receiver, type)));

    private static bool DerivesFrom(TypeDefinition? type, TypeDefinition ancestor)
    {
        for (var i = 0; type is not null && i < _maxDepth; i++, type = type.BaseType?.Resolve())
        {
            if (Same(type, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private bool SameOrFriendAssembly(TypeDefinition declaring)
    {
        if (Same(method.DeclaringType.Module, declaring.Module))
        {
            return true;
        }

        var accessing = method.Module.Assembly?.Name.Name;

        return declaring.Module.Assembly is { HasCustomAttributes: true } assembly
            && assembly.CustomAttributes.Any(a => a.AttributeType.FullName == _internalsVisibleTo
                && a.ConstructorArguments is [{ Value: string friend }]
                && string.Equals(friend.Split(',')[0].Trim(), accessing, StringComparison.OrdinalIgnoreCase));
    }

    private static bool Same(ModuleDefinition a, ModuleDefinition b) => string.Equals(a.Assembly?.Name.Name, b.Assembly?.Name.Name, StringComparison.OrdinalIgnoreCase);

    private static bool Same(TypeDefinition a, TypeDefinition b) => ReferenceEquals(a, b) || (a.FullName == b.FullName && Same(a.Module, b.Module));
}
