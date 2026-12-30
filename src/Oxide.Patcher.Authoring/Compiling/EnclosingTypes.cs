using Mono.Cecil;

namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// The types around a nested type, whose static members and nested types its code can name directly.
/// </summary>
internal static class EnclosingTypes
{
    /// <summary>
    /// Lists the types around a type in the order C# gives way to them: the outermost first, and each behind the types it derives from.
    /// </summary>
    /// <param name="type">The nested type; one that is not nested has no types around it.</param>
    /// <param name="missing">The base type whose definition was not found, or null when the list is complete.</param>
    /// <returns>The types, with the type arguments a base type is used with filled in.</returns>
    public static List<TypeReference> List(TypeDefinition type, out TypeReference? missing)
    {
        missing = null;
        var innermostFirst = new List<TypeReference>();
        for (var outer = type.DeclaringType; outer is not null; outer = outer.DeclaringType)
        {
            innermostFirst.Add(outer);
            if (outer.IsValueType)
            {
                continue;
            }

            TypeReference current = outer;
            var definition = outer;
            while (definition.BaseType is { FullName: not "System.Object" } declared)
            {
                current = Substitute(declared, current as GenericInstanceType);
                innermostFirst.Add(current);
                if (Resolve(current) is not { } found)
                {
                    missing = current;

                    return [];
                }

                definition = found;
            }
        }

        innermostFirst.Reverse();

        return innermostFirst;
    }

    private static TypeDefinition? Resolve(TypeReference type)
    {
        try
        {
            return type.Resolve();
        }
        catch (AssemblyResolutionException)
        {
            return null;
        }
    }

    /// <summary>
    /// Replaces the type parameters in the base type of a generic type by the arguments that type is used with.
    /// </summary>
    private static TypeReference Substitute(TypeReference type, GenericInstanceType? user)
    {
        switch (type)
        {
            case GenericParameter { Type: GenericParameterType.Type } parameter when user is not null:
                return user.GenericArguments[parameter.Position];
            case GenericInstanceType generic:
                var result = new GenericInstanceType(generic.ElementType);
                foreach (var argument in generic.GenericArguments)
                {
                    result.GenericArguments.Add(Substitute(argument, user));
                }

                return result;
            case ArrayType { IsVector: true } vector:
                return new ArrayType(Substitute(vector.ElementType, user));
            case ArrayType array:
                return new ArrayType(Substitute(array.ElementType, user), array.Rank);
            default:
                return type;
        }
    }
}
