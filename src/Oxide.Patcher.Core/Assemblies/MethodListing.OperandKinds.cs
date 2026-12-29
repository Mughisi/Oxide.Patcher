using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Which operand kind of a Modify instruction holds an operand again, so that the hook builds the instruction the method has. The applier finds a member by the
/// names in the text, not by the method's own reference, so a spelling it would read as another member, or cannot read, has no kind.
/// </summary>
public static partial class MethodListing
{
    private static OpType? OperandKind(Instruction instruction, MethodDefinition method, Dictionary<Instruction, int> positions)
    {
        if (instruction.OpCode.OperandType == OperandType.InlineNone)
        {
            return OpType.None;
        }

        return instruction.Operand switch
        {
            null => OpType.None,
            Instruction target => positions.ContainsKey(target) ? OpType.Instruction : null,
            string => OpType.String,
            VariableDefinition => OpType.Variable,
            ParameterDefinition parameter => parameter.Index < 0 ? null : OpType.Parameter,
            FieldReference field => IsReadBack(field, method.DeclaringType) ? OpType.Field : null,
            MethodReference called => IsReadBack(called, method.Module) ? OpType.Method : null,
            TypeReference type => IsSpelled(type, method.Module) ? OpType.Type : null,
            sbyte => OpType.SByte,
            byte => OpType.Byte,
            int => OpType.Int32,
            long => OpType.Int64,
            float => OpType.Single,
            double => OpType.Double,
            _ => null,
        };
    }

    // The applier looks a type up by its name: an array, a by-reference or pointer type and a generic parameter have none.
    private static bool IsPlain(TypeReference type) => type is not (TypeSpecification or GenericParameter);

    // It builds a generic type from the names of its arguments, which it reads up to the first closing bracket.
    private static bool IsSpelled(TypeReference type, ModuleDefinition hooked) =>
        type is GenericInstanceType generic
            ? IsPlain(generic.ElementType) && generic.GenericArguments.All(IsPlain) && CanBeWritten(generic.ElementType, generic.GenericArguments, hooked)
            : IsPlain(type);

    // The applier imports an instance of a generic type or method only when the generic one is another assembly's. The arguments of one of the hooked
    // assembly's own stay as it found them, and one of another assembly cannot be written then.
    private static bool CanBeWritten(TypeReference generic, IEnumerable<TypeReference> arguments, ModuleDefinition hooked)
    {
        try
        {
            return generic.Resolve()?.Module != hooked || arguments.All(argument => argument.Resolve()?.Module == hooked);
        }
        catch (AssemblyResolutionException)
        {
            return false;
        }
    }

    private static bool IsReadBack(FieldReference field, TypeDefinition hooked) =>
        !field.Name.Contains('|', StringComparison.Ordinal) && IsSpelledOwner(field.DeclaringType, hooked) && IsFirstOfItsName(field, hooked);

    // The one generic type instance the applier can write a field of is the hooked method's own, through its own parameters.
    private static bool IsSpelledOwner(TypeReference owner, TypeDefinition hooked) =>
        owner is not GenericInstanceType generic
            ? IsPlain(owner)
            : generic.ElementType.FullName == hooked.FullName
                && generic.GenericArguments.Count == hooked.GenericParameters.Count
                && generic.GenericArguments.Select((argument, i) => argument is GenericParameter { Type: GenericParameterType.Type } parameter && parameter.Position == i).All(static own => own);

    // The applier takes the first field of the name that the type declares, whatever its type, and reads the hooked type's name as the type of the patched
    // assembly, whatever assembly the operand names.
    private static bool IsFirstOfItsName(FieldReference field, TypeDefinition hooked)
    {
        try
        {
            var named = field.DeclaringType.GetElementType();
            var type = named.FullName == hooked.FullName ? hooked : named.Resolve();
            var first = type?.Fields.FirstOrDefault(other => other.Name == field.Name);

            return first is not null && first == field.Resolve();
        }
        catch (AssemblyResolutionException)
        {
            return false;
        }
    }

    private static bool IsReadBack(MethodReference method, ModuleDefinition hooked)
    {
        var instance = method as GenericInstanceMethod;
        var element = instance?.ElementMethod ?? method;
        var declaring = method.DeclaringType;

        // Brackets, parentheses and commas in a name would be read as the ones around type arguments and parameter types.
        if (!IsSpelled(declaring, hooked) || element.Name.AsSpan().IndexOfAny("[(,") >= 0)
        {
            return false;
        }

        // A generic method of a generic type is built without the type's arguments.
        if (instance is not null && (declaring is GenericInstanceType || !instance.GenericArguments.All(IsPlain) || !CanBeWritten(declaring, instance.GenericArguments, hooked)))
        {
            return false;
        }

        // The applier puts the type's argument where a parameter is a generic parameter of the type; the method's own reference keeps the parameter.
        if (declaring is GenericInstanceType && element.Parameters.Any(static parameter => parameter.ParameterType is GenericParameter { Type: GenericParameterType.Type }))
        {
            return false;
        }

        var signature = NeedsSignature(element, instance is not null);
        if (signature && !element.Parameters.All(static parameter => IsPlain(parameter.ParameterType)))
        {
            return false;
        }

        try
        {
            // The method the applier would take: the first of the name that fits, whatever it returns.
            var found = declaring.Resolve()?.Methods.FirstOrDefault(other => other.Name == element.Name
                && (signature ? HasParametersOf(other, element) : instance is null || other.HasGenericParameters));

            return found is not null && found == element.Resolve();
        }
        catch (AssemblyResolutionException)
        {
            return false;
        }
    }

    private static bool HasParametersOf(MethodDefinition method, MethodReference other) =>
        method.Parameters.Select(static parameter => parameter.ParameterType.FullName)
            .SequenceEqual(other.Parameters.Select(static parameter => parameter.ParameterType.FullName), StringComparer.Ordinal);
}
