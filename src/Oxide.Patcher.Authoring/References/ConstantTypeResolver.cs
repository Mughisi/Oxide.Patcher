using Mono.Cecil;

namespace Oxide.Patcher.Authoring.References;

/// <summary>
/// Lets Cecil write an assembly without the assemblies its constants take their types from.
/// </summary>
/// <remarks>
/// Cecil looks up the type of a constant to learn how to encode it, and only an enum of another assembly has a value and no encoding of its own.
/// For a type that cannot be found, the answer is an enum of <c>object</c>, which makes Cecil encode each value as the kind of number it already is.
/// </remarks>
internal sealed class ConstantTypeResolver(IAssemblyResolver assemblies) : MetadataResolver(assemblies)
{
    /// <inheritdoc />
    public override TypeDefinition Resolve(TypeReference type)
    {
        try
        {
            if (base.Resolve(type) is { } definition)
            {
                return definition;
            }
        }
        catch (AssemblyResolutionException)
        {
            // Answered below, as for a type its assembly does not have.
        }

        var stand = new TypeDefinition(type.Namespace, type.Name, TypeAttributes.Public | TypeAttributes.Sealed, new TypeReference("System", "Enum", type.Module, type.Scope));
        stand.Fields.Add(new FieldDefinition("value__", FieldAttributes.Public | FieldAttributes.SpecialName, type.Module.TypeSystem.Object));

        return stand;
    }
}
