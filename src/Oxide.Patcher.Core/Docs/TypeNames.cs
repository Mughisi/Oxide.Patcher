using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mono.Cecil;

namespace Oxide.Patcher.Docs;

/// <summary>
/// Readable type names for the documentation.
/// </summary>
internal static partial class TypeNames
{
    [GeneratedRegex(@"`\d+", RegexOptions.CultureInvariant)]
    private static partial Regex Arity();

    [GeneratedRegex(@"[\w./]+", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    /// <summary>
    /// Gets the readable name of a type: C# keywords for the primitives, no namespace for them, generic arguments in angle brackets, <c>Outer.Inner</c> for nested types.
    /// </summary>
    /// <param name="type">The type; null gives <c>Unknown</c>.</param>
    /// <returns>The name.</returns>
    public static string Readable(TypeReference? type)
    {
        switch (type)
        {
            case null:
                return "Unknown";
            case ByReferenceType byReference:
                return Readable(byReference.ElementType);
            case ArrayType array:
                return Readable(array.ElementType) + "[]";
            case GenericInstanceType generic:
                var baseName = StripArity(generic.ElementType.Name);
                if (generic.ElementType.DeclaringType is not null)
                {
                    baseName = Readable(generic.ElementType.DeclaringType) + "." + baseName;
                }

                return $"{baseName}<{string.Join(", ", generic.GenericArguments.Select(Readable))}>";
        }

        var name = StripArity(type.Name);
        var primitive = MapPrimitive(name);
        if (primitive != name)
        {
            return primitive;
        }

        if (type.DeclaringType is not null)
        {
            return Readable(type.DeclaringType) + "." + name;
        }

        return string.IsNullOrEmpty(type.Namespace) ? name : type.Namespace + "." + name;
    }

    /// <summary>
    /// Makes a type name written as the runtime spells it readable: no arity, no namespace, <c>/</c> as <c>.</c>, C# keywords for the primitives, a space after each comma.
    /// </summary>
    /// <param name="name">The name; null or empty is returned as it is.</param>
    /// <returns>The readable name.</returns>
    public static string? Transform(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }

        var stripped = Arity().Replace(name, string.Empty);
        var transformed = Token().Replace(stripped, match =>
        {
            var parts = match.Value.Split('/');
            var lastDot = parts[0].LastIndexOf('.');
            if (lastDot >= 0)
            {
                parts[0] = parts[0][(lastDot + 1)..];
            }

            return MapPrimitive(string.Join('.', parts));
        });

        return transformed.Replace(",", ", ", StringComparison.Ordinal);
    }

    /// <summary>
    /// The name of a type with the <c>`n</c> of its arity removed.
    /// </summary>
    /// <param name="name">The type name.</param>
    /// <returns>The name up to the backtick.</returns>
    public static string StripArity(string name)
    {
        var index = name.IndexOf('`', StringComparison.Ordinal);

        return index > 0 ? name[..index] : name;
    }

    /// <summary>
    /// Spells a type the way the decompiler's type system does (<c>ReflectionName</c>): <c>Outer+Inner</c>, <c>List`1[[System.String]]</c>,
    /// <c>System.String[]</c>, <c>System.Int32&amp;</c>. The input of <see cref="Transform"/> for the type of a field.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>The reflection style name.</returns>
    public static string Reflection(TypeReference type)
    {
        switch (type)
        {
            case ByReferenceType byReference:
                return Reflection(byReference.ElementType) + "&";
            case PointerType pointer:
                return Reflection(pointer.ElementType) + "*";
            case ArrayType array:
                return Reflection(array.ElementType) + "[" + new string(',', Math.Max(array.Rank - 1, 0)) + "]";
            case GenericParameter parameter:
                return (parameter.Type == GenericParameterType.Method ? "``" : "`") + parameter.Position.ToString(CultureInfo.InvariantCulture);
            case GenericInstanceType generic:
                var builder = new StringBuilder(Reflection(generic.ElementType)).Append('[');
                for (var i = 0; i < generic.GenericArguments.Count; i++)
                {
                    builder.Append(i > 0 ? ",[" : "[").Append(Reflection(generic.GenericArguments[i])).Append(']');
                }

                return builder.Append(']').ToString();
        }

        return type.DeclaringType is not null
            ? Reflection(type.DeclaringType) + "+" + type.Name
            : string.IsNullOrEmpty(type.Namespace) ? type.Name : type.Namespace + "." + type.Name;
    }

    private static string MapPrimitive(string name) => name switch
    {
        "String" => "string",
        "Integer" => "int",
        "Boolean" => "bool",
        "Object" => "object",
        "UInt16" => "ushort",
        "UInt32" => "uint",
        "UInt64" => "ulong",
        "Int16" => "short",
        "Int32" => "int",
        "Int64" => "long",
        "Byte" => "byte",
        "Void" => "void",
        "Single" => "float",
        "Double" => "double",
        _ => name
    };
}
