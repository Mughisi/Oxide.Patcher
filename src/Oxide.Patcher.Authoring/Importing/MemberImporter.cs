using Mono.Cecil;

namespace Oxide.Patcher.Authoring.Importing;

/// <summary>
/// Turns the types and members a compiled snippet refers to into those the game assembly uses.
/// </summary>
/// <remarks>
/// <para>
/// What the snippet took from the publicized copy of the game assembly becomes the definition in the game assembly itself, with the accessibility it
/// has there; everything else becomes a reference of the game's module.
/// </para>
/// <para>
/// The first type or member that cannot be used is kept in <see cref="Problem"/>. The result of that call, and of every later one, is a stand-in.
/// </para>
/// </remarks>
/// <param name="game">The module of the game method.</param>
/// <param name="snippet">The module of the compiled snippet.</param>
internal sealed class MemberImporter(ModuleDefinition game, ModuleDefinition snippet)
{
    /// <summary>
    /// Why something cannot be used, or null.
    /// </summary>
    public string? Problem { get; private set; }

    /// <summary>
    /// Whether two types are the same by their names. The assemblies are not compared: one type can be reached through several.
    /// </summary>
    public static bool Same(TypeReference a, TypeReference b) => (a, b) switch
    {
        (GenericParameter x, GenericParameter y) => x.Type == y.Type && x.Position == y.Position,
        (GenericInstanceType x, GenericInstanceType y) => Same(x.ElementType, y.ElementType)
            && x.GenericArguments.Count == y.GenericArguments.Count && x.GenericArguments.Zip(y.GenericArguments, Same).All(same => same),
        (ArrayType x, ArrayType y) => x.Rank == y.Rank && x.IsVector == y.IsVector && Same(x.ElementType, y.ElementType),
        (IModifierType x, IModifierType y) => a.GetType() == b.GetType() && Same(x.ModifierType, y.ModifierType) && Same(x.ElementType, y.ElementType),
        (FunctionPointerType, FunctionPointerType) => a.FullName == b.FullName,
        (TypeSpecification x, TypeSpecification y) => a.GetType() == b.GetType() && Same(x.ElementType, y.ElementType),
        (GenericParameter or TypeSpecification, _) or (_, GenericParameter or TypeSpecification) => false,
        _ => a.FullName == b.FullName
    };

    /// <summary>
    /// Imports a type.
    /// </summary>
    public TypeReference Import(TypeReference type) => Import(type, null, null);

    /// <summary>
    /// Imports a method.
    /// </summary>
    public MethodReference Import(MethodReference method)
    {
        if (method is GenericInstanceMethod generic)
        {
            var instance = new GenericInstanceMethod(Import(generic.ElementMethod));
            foreach (var argument in generic.GenericArguments)
            {
                instance.GenericArguments.Add(Import(argument));
            }

            return instance;
        }

        var declaring = Import(method.DeclaringType);
        if (GameDefinition(declaring) is { } definition)
        {
            if (definition.Methods.FirstOrDefault(candidate => Same(candidate, method)) is not { } found)
            {
                Refuse($"The game has no method {method.FullName}.");

                return method;
            }

            if (declaring == definition)
            {
                return found;
            }
        }

        var reference = new MethodReference(method.Name, game.TypeSystem.Void, declaring)
        {
            HasThis = method.HasThis,
            ExplicitThis = method.ExplicitThis,
            CallingConvention = method.CallingConvention
        };
        foreach (var parameter in method.GenericParameters)
        {
            reference.GenericParameters.Add(new GenericParameter(parameter.Name, reference));
        }

        reference.ReturnType = Import(method.ReturnType, reference, declaring);
        foreach (var parameter in method.Parameters)
        {
            reference.Parameters.Add(new ParameterDefinition(Import(parameter.ParameterType, reference, declaring)));
        }

        return reference;
    }

    /// <summary>
    /// Imports a field.
    /// </summary>
    public FieldReference Import(FieldReference field)
    {
        var declaring = Import(field.DeclaringType);
        if (GameDefinition(declaring) is { } definition)
        {
            if (definition.Fields.FirstOrDefault(candidate => candidate.Name == field.Name && Same(candidate.FieldType, field.FieldType)) is not { } found)
            {
                Refuse($"The game has no field {field.FullName}.");

                return field;
            }

            if (declaring == definition)
            {
                return found;
            }
        }

        return new FieldReference(field.Name, Import(field.FieldType, null, declaring), declaring);
    }

    private static bool Same(MethodDefinition candidate, MethodReference method) =>
        candidate.Name == method.Name
        && candidate.HasThis == method.HasThis
        && candidate.GenericParameters.Count == method.GenericParameters.Count
        && candidate.Parameters.Count == method.Parameters.Count
        && Same(candidate.ReturnType, method.ReturnType)
        && candidate.Parameters.Zip(method.Parameters, (a, b) => Same(a.ParameterType, b.ParameterType)).All(same => same);

    /// <summary>
    /// The definition behind an imported type of the game assembly, instantiated or not; null for an array and for a type of another assembly.
    /// </summary>
    private static TypeDefinition? GameDefinition(TypeReference imported) => (imported is GenericInstanceType generic ? generic.ElementType : imported) as TypeDefinition;

    /// <param name="type">The type.</param>
    /// <param name="method">The imported method whose signature the type stands in, if any; its type parameters are used.</param>
    /// <param name="declaring">The imported type of the member whose signature the type stands in, if any; its type parameters are used.</param>
    private TypeReference Import(TypeReference type, MethodReference? method, TypeReference? declaring)
    {
        switch (type)
        {
            case GenericParameter parameter:
                return Import(parameter, parameter.Type == GenericParameterType.Method ? method : declaring?.GetElementType());
            case GenericInstanceType generic:
                var instance = new GenericInstanceType(Import(generic.ElementType, method, declaring));
                foreach (var argument in generic.GenericArguments)
                {
                    instance.GenericArguments.Add(Import(argument, method, declaring));
                }

                return instance;
            case ArrayType array:
                return Import(array, Import(array.ElementType, method, declaring));
            case ByReferenceType reference:
                return new ByReferenceType(Import(reference.ElementType, method, declaring));
            case PointerType pointer:
                return new PointerType(Import(pointer.ElementType, method, declaring));
            case PinnedType pinned:
                return new PinnedType(Import(pinned.ElementType, method, declaring));
            case RequiredModifierType required:
                return new RequiredModifierType(Import(required.ModifierType, method, declaring), Import(required.ElementType, method, declaring));
            case OptionalModifierType optional:
                return new OptionalModifierType(Import(optional.ModifierType, method, declaring), Import(optional.ElementType, method, declaring));
            case TypeSpecification:
                return Refuse($"The code uses a kind of type that cannot be carried over: {type.FullName}.");
            default:
                return ImportNamed(type);
        }
    }

    private TypeReference Import(GenericParameter parameter, IGenericParameterProvider? owner)
    {
        if (owner is null)
        {
            return Refuse("The code uses a type parameter outside of a generic type or method.");
        }

        while (owner.GenericParameters.Count <= parameter.Position)
        {
            owner.GenericParameters.Add(new GenericParameter(owner));
        }

        return owner.GenericParameters[parameter.Position];
    }

    private static ArrayType Import(ArrayType array, TypeReference element)
    {
        var result = new ArrayType(element, array.Rank);
        if (!array.IsVector)
        {
            // The bounds are part of the signature.
            result.Dimensions.Clear();
            foreach (var dimension in array.Dimensions)
            {
                result.Dimensions.Add(dimension);
            }
        }

        return result;
    }

    private TypeReference ImportNamed(TypeReference type)
    {
        // Only what belongs to the snippet's own assembly is a definition or lies in a module.
        if (type is TypeDefinition || type.Scope is not AssemblyNameReference assembly || assembly.Name == snippet.Assembly.Name.Name)
        {
            return Refuse("The code refers to something the compiler generated around it, which the game does not have.");
        }

        if (!string.Equals(assembly.Name, game.Assembly?.Name.Name, StringComparison.OrdinalIgnoreCase))
        {
            return game.ImportReference(type);
        }

        return FindInGame(type) ?? Refuse($"The game has no type {type.FullName}.");
    }

    private TypeDefinition? FindInGame(TypeReference type) =>
        type.DeclaringType is null
            ? game.GetType(type.Namespace, type.Name)
            : FindInGame(type.DeclaringType)?.NestedTypes.FirstOrDefault(nested => nested.Name == type.Name);

    private TypeReference Refuse(string problem)
    {
        Problem ??= problem;

        return game.TypeSystem.Object;
    }
}
