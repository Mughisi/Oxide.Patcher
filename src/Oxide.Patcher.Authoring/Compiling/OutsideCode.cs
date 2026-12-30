using Mono.Cecil;

namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// Compiled code of a hook that relies on something the compiler generated outside of its method, which the game does not get.
/// </summary>
/// <param name="Offset">The offset of the instruction.</param>
/// <param name="Message">What in the C# code may cause it.</param>
internal sealed record OutsideCode(int Offset, string Message)
{
    /// <summary>
    /// Finds the first use of a generated type or member other than the marker.
    /// </summary>
    /// <returns>The place, or null when the method stands on its own.</returns>
    public static OutsideCode? Find(MethodDefinition body)
    {
        foreach (var instruction in body.Body.Instructions)
        {
            var type = instruction.Operand switch
            {
                TypeReference operand => Generated(operand),
                MethodReference { DeclaringType.Name: SnippetWrapper.MarkerName } => null,
                MethodReference operand => Generated(operand),
                FieldReference operand => Generated(operand.DeclaringType) ?? Generated(operand.FieldType),
                _ => null
            };
            if (type is not null)
            {
                return new OutsideCode(instruction.Offset, Explain(type));
            }
        }

        var other = body.Body.Variables.Select(variable => Generated(variable.VariableType))
            .Concat(body.Body.ExceptionHandlers.Select(handler => handler.CatchType is { } type ? Generated(type) : null))
            .FirstOrDefault(type => type is not null);

        return other is null ? null : new OutsideCode(0, Explain(other));
    }

    private static TypeDefinition? Generated(MethodReference method) =>
        Generated(method.DeclaringType)
        ?? Generated(method.ReturnType)
        ?? method.Parameters.Select(parameter => Generated(parameter.ParameterType)).FirstOrDefault(type => type is not null)
        ?? (method as GenericInstanceMethod)?.GenericArguments.Select(Generated).FirstOrDefault(type => type is not null);

    /// <summary>
    /// The part of a type that is defined next to the code, if any.
    /// </summary>
    private static TypeDefinition? Generated(TypeReference type) => type switch
    {
        TypeDefinition definition => definition,
        GenericInstanceType generic => Generated(generic.ElementType) ?? generic.GenericArguments.Select(Generated).FirstOrDefault(found => found is not null),
        TypeSpecification specification => Generated(specification.ElementType),
        _ => null
    };

    private static string Explain(TypeDefinition type)
    {
        var cause = type.Name switch
        {
            SnippetWrapper.ClassName => "'this' where the compiler has to infer its type; cast it to the type of the game first",
            "<>O" => "a delegate for a static method",
            _ when type.Name.StartsWith("<>f__AnonymousType", StringComparison.Ordinal) => "an anonymous type",
            _ when type.Name.StartsWith("<>o__", StringComparison.Ordinal) => "dynamic",
            _ => "an array with a list of values (assign the elements one by one), a switch over many strings or a switch expression without a default"
        };

        return $"This code needs something the compiler puts outside of the method, which is not supported in a C# hook. The cause can be {cause}.";
    }
}
