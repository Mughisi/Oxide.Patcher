using Mono.Cecil;
using Oxide.Patcher.Patching;

namespace Oxide.Patcher.Docs;

/// <summary>
/// Finds the type of a field a Modify hook loads.
/// </summary>
/// <param name="assemblies">The patched assemblies.</param>
internal sealed class FieldTypeLookup(PatchedAssemblies assemblies)
{
    private readonly AssemblyIndexCache _indexes = new();

    /// <summary>
    /// Looks a field up in a type or its base types.
    /// </summary>
    /// <param name="assemblyName">The assembly name without <c>.dll</c>.</param>
    /// <param name="typeName">The Cecil full name of the declaring type.</param>
    /// <param name="fieldName">The field name.</param>
    /// <returns>The field name and its type spelled as the decompiler's type system spells it; <c>unknown</c> and <c>object</c> when the field is not found.</returns>
    public (string Name, string Type) Find(string assemblyName, string typeName, string fieldName)
    {
        var assembly = assemblies.Get(assemblyName + ".dll");
        var type = assembly is null ? null : _indexes.For(assembly).FindType(typeName);
        for (var depth = 0; type is not null && depth < 64; depth++)
        {
            var field = type.Fields.FirstOrDefault(f => f.Name == fieldName);
            if (field is not null)
            {
                return field.FieldType is GenericParameter parameter
                    ? (field.Name, ConstraintClassName(parameter))
                    : (field.Name, TypeNames.Reflection(field.FieldType));
            }

            type = BaseOf(type);
        }

        return ("unknown", "object");
    }

    private static string ConstraintClassName(GenericParameter parameter)
    {
        foreach (var constraint in parameter.Constraints)
        {
            var resolved = Resolve(constraint.ConstraintType);
            if (resolved is { IsInterface: false })
            {
                return resolved.Name;
            }
        }

        return "Object";
    }

    private static TypeDefinition? BaseOf(TypeDefinition type) => Resolve(type.BaseType);

    private static TypeDefinition? Resolve(TypeReference? type)
    {
        try
        {
            return type?.Resolve();
        }
        catch (AssemblyResolutionException)
        {
            return null;
        }
    }
}
