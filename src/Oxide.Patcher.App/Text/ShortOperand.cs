using System.Text;
using Mono.Cecil;

namespace Oxide.Patcher.App.Text;

/// <summary>
/// The short form of an instruction's operand, for reading: a member without its assembly and type, a method with the short names of its parameter types, a type without its namespace. The full
/// form (<see cref="Oxide.Patcher.Assemblies.Models.ListedInstruction.Operand"/>) stays what is copied and what an edit takes.
/// </summary>
internal static class ShortOperand
{
    /// <summary>
    /// The short form of <paramref name="operand"/>, or null when it has no shorter form than the listing's (a string, a number, a branch target, a variable).
    /// </summary>
    /// <param name="operand">The operand of a Cecil instruction.</param>
    /// <returns>The short form, or null.</returns>
    public static string? Of(object? operand) => operand switch
    {
        MethodReference method => Method(method),
        FieldReference field => field.Name,
        TypeReference type => Type(type, null),
        _ => null,
    };

    private static string Method(MethodReference method)
    {
        var text = new StringBuilder();

        // A constructor's own name says nothing, so it is told with its type.
        if (method.Name is ".ctor" or ".cctor")
        {
            text.Append(Type(method.DeclaringType, method));
        }

        text.Append(method.Name);
        if (method is GenericInstanceMethod generic)
        {
            text.Append('<').AppendJoin(", ", generic.GenericArguments.Select(argument => Type(argument, null))).Append('>');
        }

        return text.Append('(').AppendJoin(", ", method.Parameters.Select(parameter => Type(parameter.ParameterType, method))).Append(')').ToString();
    }

    // A generic parameter of a member's signature reads as the type the call gives it, when it gives one.
    private static string Type(TypeReference type, MethodReference? of)
    {
        switch (type)
        {
            case GenericParameter parameter:
                var arguments = parameter.Type == GenericParameterType.Method
                    ? (of as GenericInstanceMethod)?.GenericArguments
                    : (of?.DeclaringType as GenericInstanceType)?.GenericArguments;

                return arguments is not null && parameter.Position < arguments.Count ? Type(arguments[parameter.Position], null) : parameter.Name;
            case ArrayType array:
                return Type(array.ElementType, of) + "[" + new string(',', array.Rank - 1) + "]";
            case ByReferenceType reference:
                return Type(reference.ElementType, of) + "&";
            case PointerType pointer:
                return Type(pointer.ElementType, of) + "*";
            case TypeSpecification specification when specification is not GenericInstanceType and not FunctionPointerType:
                return Type(specification.ElementType, of);
            case GenericInstanceType instance:
                return Name(instance.ElementType) + "<" + string.Join(", ", instance.GenericArguments.Select(argument => Type(argument, of))) + ">";
            default:
                return Name(type);
        }
    }

    private static string Name(TypeReference type)
    {
        if (Keyword(type) is { } keyword)
        {
            return keyword;
        }

        var tick = type.Name.IndexOf('`', StringComparison.Ordinal);
        var name = tick < 0 ? type.Name : type.Name[..tick];

        return type.DeclaringType is { } outer ? Name(outer) + "." + name : name;
    }

    private static string? Keyword(TypeReference type) => type.Namespace != "System" || type.DeclaringType is not null
        ? null
        : type.Name switch
        {
            "Boolean" => "bool",
            "Byte" => "byte",
            "SByte" => "sbyte",
            "Char" => "char",
            "Int16" => "short",
            "UInt16" => "ushort",
            "Int32" => "int",
            "UInt32" => "uint",
            "Int64" => "long",
            "UInt64" => "ulong",
            "Single" => "float",
            "Double" => "double",
            "Decimal" => "decimal",
            "String" => "string",
            "Object" => "object",
            "Void" => "void",
            _ => null,
        };
}
