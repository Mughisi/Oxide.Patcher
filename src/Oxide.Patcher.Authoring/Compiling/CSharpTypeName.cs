using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Mono.Cecil;

namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// Writes types of an assembly as C#.
/// </summary>
internal static class CSharpTypeName
{
    private const string _global = "global::";

    /// <summary>
    /// The type as C# that means the same in any context, or null when C# cannot express it: a compiler-generated name, a pointer, a reference
    /// or an open generic type.
    /// </summary>
    public static string? Write(TypeReference type)
    {
        type = WithoutModifiers(type);
        switch (type)
        {
            case ArrayType:
                return WriteArray(type);
            case GenericInstanceType generic:
                var arguments = new List<string>();
                foreach (var argument in generic.GenericArguments)
                {
                    if (Write(argument) is not { } text)
                    {
                        return null;
                    }

                    arguments.Add(text);
                }

                return WriteNamed(generic.ElementType, arguments);
            case TypeSpecification or GenericParameter:
                return null;
            default:
                return WriteNamed(type, []);
        }
    }

    /// <summary>
    /// The name of a type in the form a user writes it, for messages.
    /// </summary>
    public static string Display(TypeReference type) =>
        Write(type)?.Replace(_global, "", StringComparison.Ordinal).Replace("@", "", StringComparison.Ordinal) ?? type.FullName;

    /// <summary>
    /// A dotted name with every part escaped, or null when a part is no C# identifier.
    /// </summary>
    public static string? Escape(string dottedName)
    {
        var parts = dottedName.Split('.');

        return parts.All(SyntaxFacts.IsValidIdentifier) ? string.Join('.', parts.Select(part => "@" + part)) : null;
    }

    /// <summary>
    /// The type without its custom modifiers, which C# has no syntax for.
    /// </summary>
    public static TypeReference WithoutModifiers(TypeReference type)
    {
        while (type is IModifierType modifier)
        {
            type = modifier.ElementType;
        }

        return type;
    }

    private static string? WriteArray(TypeReference type)
    {
        // C# lists the ranks from the outermost array inwards, behind the innermost element type.
        var ranks = new StringBuilder();
        while (type is ArrayType array)
        {
            if (array is { Rank: 1, IsVector: false })
            {
                return null;
            }

            ranks.Append('[').Append(',', array.Rank - 1).Append(']');
            type = WithoutModifiers(array.ElementType);
        }

        return Write(type) is { } element ? element + ranks : null;
    }

    private static string? WriteNamed(TypeReference type, List<string> arguments)
    {
        // The generic arguments of a nested type start with those of the types around it.
        var chain = new Stack<TypeReference>();
        for (var current = type; current is not null; current = current.DeclaringType)
        {
            chain.Push(current);
        }

        var text = new StringBuilder(_global);
        if (chain.Peek().Namespace is { Length: > 0 } space)
        {
            if (Escape(space) is not { } escaped)
            {
                return null;
            }

            text.Append(escaped).Append('.');
        }

        var used = 0;
        foreach (var part in chain)
        {
            var name = part.Name;
            var arity = 0;
            var tick = name.IndexOf('`', StringComparison.Ordinal);
            if (tick >= 0)
            {
                if (!int.TryParse(name.AsSpan(tick + 1), NumberStyles.None, CultureInfo.InvariantCulture, out arity))
                {
                    return null;
                }

                name = name[..tick];
            }

            if (!SyntaxFacts.IsValidIdentifier(name) || used + arity > arguments.Count)
            {
                return null;
            }

            text.Append(part == chain.First() ? "@" : ".@").Append(name);
            if (arity > 0)
            {
                text.Append('<').AppendJoin(", ", arguments.Skip(used).Take(arity)).Append('>');
                used += arity;
            }
        }

        return used == arguments.Count ? text.ToString() : null;
    }
}
