using Mono.Cecil;

namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// The field that holds a captured local: the compiler moves a local that a lambda or a local function uses into an object, which a local of the method holds.
/// </summary>
/// <param name="Definition">The field.</param>
/// <param name="Holder">The type of the local that holds the object, with its generic arguments.</param>
/// <param name="Type">The type of the field in that object, its type parameters replaced by the arguments.</param>
internal sealed record CapturedField(FieldDefinition Definition, TypeReference Holder, TypeReference Type)
{
    /// <summary>
    /// Whether the local is the object itself, a struct, and not a reference to it.
    /// </summary>
    public bool IsHeldByValue => Definition.DeclaringType.IsValueType;

    /// <summary>
    /// Finds the field in the type of a local.
    /// </summary>
    /// <returns>The field, or null when the local is no object with an instance field of that name.</returns>
    public static CapturedField? Find(TypeReference local, string name)
    {
        var holder = CSharpTypeName.WithoutModifiers(local);

        // Resolving an array or a reference gives its element type, whose fields the local does not have.
        if (holder is GenericParameter or TypeSpecification and not GenericInstanceType)
        {
            return null;
        }

        FieldDefinition? field;
        try
        {
            field = holder.Resolve()?.Fields.FirstOrDefault(candidate => !candidate.IsStatic && candidate.Name == name);
        }
        catch (AssemblyResolutionException)
        {
            return null;
        }

        return field is null ? null : new CapturedField(field, holder, Close(field.FieldType, holder as GenericInstanceType));
    }

    /// <summary>
    /// The field as an instruction of a module names it.
    /// </summary>
    public FieldReference In(ModuleDefinition module)
    {
        var field = Definition.Module == module ? Definition : module.ImportReference(Definition);

        // On a generic object the field keeps the type it is declared with.
        return Holder is GenericInstanceType ? new FieldReference(field.Name, field.FieldType, Holder) : field;
    }

    private static TypeReference Close(TypeReference type, GenericInstanceType? holder)
    {
        switch (CSharpTypeName.WithoutModifiers(type))
        {
            case GenericParameter { Type: GenericParameterType.Type } parameter when holder is not null:
                return holder.GenericArguments[parameter.Position];
            case GenericInstanceType generic:
                var instance = new GenericInstanceType(generic.ElementType);
                foreach (var argument in generic.GenericArguments)
                {
                    instance.GenericArguments.Add(Close(argument, holder));
                }

                return instance;
            case ArrayType { IsVector: true } array:
                return new ArrayType(Close(array.ElementType, holder));
            case ArrayType array:
                return new ArrayType(Close(array.ElementType, holder), array.Rank);
            case var other:
                return other;
        }
    }
}
