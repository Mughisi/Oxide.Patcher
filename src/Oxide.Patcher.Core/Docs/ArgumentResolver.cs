using System.Globalization;
using Mono.Cecil;

namespace Oxide.Patcher.Docs;

/// <summary>
/// Works out the name and readable type of one argument token (<c>this</c>, <c>a0</c>, <c>l1</c>, <c>r2</c>, <c>p0.Field.Property</c>, <c>true</c>) of a hook on a
/// method. A token that does not name something in the method gives a problem text, never an exception.
/// </summary>
/// <param name="localNames">Where the names of locals come from; null names them after their type.</param>
internal sealed class ArgumentResolver(ILocalNameSource? localNames)
{
    private const string _unknownName = "Unknown";
    private const string _unknownType = "object";

    /// <summary>
    /// Resolves a token.
    /// </summary>
    /// <param name="token">The token as written in the argument string or built from an instruction.</param>
    /// <param name="method">The hooked method (its original body).</param>
    /// <param name="name">The argument name.</param>
    /// <param name="type">The readable type.</param>
    /// <param name="problem">What is wrong when the token names a parameter, local or instruction that does not exist; null otherwise.</param>
    /// <returns>True when the token could be resolved (a token the language does not know resolves to <c>Unknown</c>/<c>object</c>, as in the legacy tool).</returns>
    public bool TryResolve(string token, MethodDefinition method, out string name, out string type, out string? problem)
    {
        problem = null;
        var head = token.ToLowerInvariant();
        string[]? target = null;
        if (!string.IsNullOrEmpty(head) && token.Contains('.', StringComparison.Ordinal))
        {
            // The head of a chain is taken as written, not lower cased, so 'A0.x' is not an argument.
            var split = token.Split('.');
            head = split[0];
            target = split[1..];
        }

        if ((head.StartsWith('l') || head.StartsWith('v')) && TryIndex(head, out var index))
        {
            return ResolveLocal(method, index, target, out name, out type, out problem);
        }

        if ((head.StartsWith('a') || head.StartsWith('p')) && TryIndex(head, out index))
        {
            return ResolveParameter(method, index, target, out name, out type, out problem);
        }

        if (head.StartsWith('r') && TryIndex(head, out index))
        {
            var instructions = method.HasBody ? method.Body.Instructions : null;
            if (instructions is null || index - 1 < 0 || index - 1 >= instructions.Count)
            {
                (name, type, problem) = (_unknownName, _unknownType, $"'{token}' refers to instruction {index - 1}, which the method does not have.");

                return false;
            }

            if (instructions[index - 1].Operand is MethodDefinition stored)
            {
                var returnType = stored.DeclaringType;
                (name, type) = (TypeArgumentName(returnType.Name), TypeNames.Readable(returnType));

                return true;
            }
        }

        if (head == "this")
        {
            if (target is not null && TryWalk(method.DeclaringType, target, out var finalType))
            {
                (name, type) = (FriendlyMemberName(target[^1]), TypeNames.Readable(finalType));

                return true;
            }

            (name, type) = ("instance", TypeNames.Readable(method.DeclaringType));

            return true;
        }

        if (head is "true" or "false")
        {
            (name, type) = ("flag", "bool");

            return true;
        }

        (name, type) = (_unknownName, _unknownType);

        return true;
    }

    /// <summary>
    /// The argument name a type gives: its name without arity and with a lower case first letter.
    /// </summary>
    /// <param name="typeName">The type name.</param>
    /// <returns>The name.</returns>
    public static string TypeArgumentName(string typeName)
    {
        var name = TypeNames.StripArity(typeName);

        return name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static bool TryIndex(string head, out int index) =>
        int.TryParse(head.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out index);

    private bool ResolveLocal(MethodDefinition method, int index, string[]? target, out string name, out string type, out string? problem)
    {
        problem = null;
        if (!method.HasBody || index < 0 || index >= method.Body.Variables.Count)
        {
            (name, type, problem) = (_unknownName, _unknownType, $"The hook refers to local {index}, which the method does not have.");

            return false;
        }

        var variableType = method.Body.Variables[index].VariableType;
        if (target is not null && TryWalk(Resolve(variableType), target, out var finalType))
        {
            (name, type) = (FriendlyMemberName(target[^1]), TypeNames.Readable(finalType));

            return true;
        }

        name = LocalName(method, index);
        type = TypeNames.Readable(variableType is ByReferenceType byReference ? byReference.ElementType : variableType);

        return true;
    }

    private static bool ResolveParameter(MethodDefinition method, int index, string[]? target, out string name, out string type, out string? problem)
    {
        problem = null;
        if (index < 0 || index >= method.Parameters.Count)
        {
            (name, type, problem) = (_unknownName, _unknownType, $"The hook refers to parameter {index}, which the method does not have.");

            return false;
        }

        var parameter = method.Parameters[index];
        if (target is not null && TryWalk(Resolve(parameter.ParameterType), target, out var finalType))
        {
            (name, type) = (FriendlyMemberName(target[^1]), TypeNames.Readable(finalType));

            return true;
        }

        (name, type) = (parameter.Name, TypeNames.Readable(parameter.ParameterType));

        return true;
    }

    private string LocalName(MethodDefinition method, int index)
    {
        var known = localNames?.GetLocalName(method, index);
        if (!string.IsNullOrEmpty(known))
        {
            return known;
        }

        var typeName = method.Body.Variables[index].VariableType.Name;

        return string.IsNullOrEmpty(typeName) ? $"V_{index}" : TypeArgumentName(typeName);
    }

    private static string FriendlyMemberName(string memberName)
    {
        // A hoisted local of a closure class, <name>5__2, is named after the local.
        if (memberName.StartsWith('<'))
        {
            var close = memberName.IndexOf('>', StringComparison.Ordinal);
            if (close > 1 && memberName[1..close].All(c => char.IsLetterOrDigit(c) || c == '_'))
            {
                return memberName[1..close];
            }
        }

        if (!memberName.EndsWith("()", StringComparison.Ordinal))
        {
            return memberName;
        }

        var method = memberName[..^2];
        if (method.Length > 3 && method.StartsWith("Get", StringComparison.Ordinal) && char.IsUpper(method[3]))
        {
            method = method[3..];
        }

        return TypeArgumentName(method);
    }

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

    private static bool TryWalk(TypeDefinition? start, string[] target, out TypeReference? finalType)
    {
        finalType = null;
        if (start is null || target.Length == 0)
        {
            return false;
        }

        var current = start;
        TypeReference? last = start;
        foreach (var step in target)
        {
            if (!TryStep(ref current, step, out last))
            {
                return false;
            }
        }

        finalType = last;

        return true;
    }

    private static bool TryStep(ref TypeDefinition? current, string target, out TypeReference? memberType)
    {
        memberType = null;
        if (current is null || string.IsNullOrEmpty(target))
        {
            return false;
        }

        while (current is not null)
        {
            if (target.Contains('(', StringComparison.Ordinal) && TryCallStep(current, target, out memberType, out var next, out var handled))
            {
                current = next;

                return handled;
            }

            if (current.IsClass && current.HasFields)
            {
                foreach (var field in current.Fields)
                {
                    if (string.Equals(field.Name, target, StringComparison.OrdinalIgnoreCase))
                    {
                        memberType = field.FieldType;
                        current = Resolve(field.FieldType);

                        return true;
                    }
                }
            }

            if (current.HasProperties)
            {
                foreach (var property in current.Properties)
                {
                    if (string.Equals(property.Name, target, StringComparison.OrdinalIgnoreCase))
                    {
                        memberType = property.PropertyType;
                        current = Resolve(property.PropertyType);

                        return true;
                    }
                }
            }

            if (current.HasInterfaces)
            {
                foreach (var implementation in current.Interfaces)
                {
                    var previous = current;
                    current = Resolve(implementation.InterfaceType);
                    if (TryStep(ref current, target, out memberType))
                    {
                        return true;
                    }

                    current = previous;
                }
            }

            current = Resolve(current.BaseType);
        }

        return false;
    }

    /// <summary>
    /// Handles a <c>Name()</c> step: a parameterless, non generic method of the type; the result says whether the walk goes on with its return type.
    /// </summary>
    private static bool TryCallStep(TypeDefinition type, string target, out TypeReference? memberType, out TypeDefinition? next, out bool succeeded)
    {
        memberType = null;
        next = type;
        succeeded = false;
        var parts = target.Split('(');
        var count = parts[1].TrimEnd(')').Split(',').Count(part => part.Length > 0);
        var method = type.Methods.FirstOrDefault(m => m.Name == parts[0] && m.Parameters.Count == count);
        if (method is null)
        {
            return false;
        }

        if (method.IsGenericInstance || method.HasGenericParameters || method.Parameters.Count > 0)
        {
            return true;
        }

        memberType = method.ReturnType;
        next = Resolve(method.ReturnType);
        succeeded = true;

        return true;
    }
}
