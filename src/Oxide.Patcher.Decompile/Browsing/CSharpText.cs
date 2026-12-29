using System.Globalization;
using System.Text;
using Mono.Cecil;
using Mono.Collections.Generic;
using Oxide.Patcher.Decompile.Browsing.Models;

namespace Oxide.Patcher.Decompile.Browsing;

/// <summary>
/// Writes the C# form of Cecil metadata: type names without namespaces, type headers and member lines. Only names, flags and attribute
/// types are read, so no referenced assembly is ever needed. Method bodies are not looked at.
/// </summary>
internal static class CSharpText
{
    private const string _attributes = "System.Runtime.CompilerServices.";

    /// <summary>
    /// The compiler made the type: its name, or that of an enclosing type, has angle brackets (<c>&lt;&gt;c</c>, <c>&lt;Run&gt;d__1</c>).
    /// </summary>
    public static bool IsCompilerGenerated(TypeDefinition type)
    {
        for (TypeDefinition? current = type; current is not null; current = current.DeclaringType)
        {
            if (current.Name.Contains('<') || current.Name.Contains('>'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The compiler made the method. Property and event accessors never count: hooks target them.
    /// </summary>
    public static bool IsCompilerGenerated(MethodDefinition method) =>
        method.Name.StartsWith('<') || (method.SemanticsAttributes == MethodSemanticsAttributes.None && Has(method, _attributes + "CompilerGeneratedAttribute"));

    /// <summary>
    /// The compiler made the field (a backing field, a cache, the value field of an enum).
    /// </summary>
    public static bool IsCompilerGenerated(FieldDefinition field) =>
        field.Name.StartsWith('<') || field.IsRuntimeSpecialName || Has(field, _attributes + "CompilerGeneratedAttribute");

    /// <summary>
    /// The metadata name without its generic arity (<c>Box`1</c> gives <c>Box</c>).
    /// </summary>
    public static string Identifier(string metadataName)
    {
        var tick = metadataName.IndexOf('`', StringComparison.Ordinal);

        return tick < 0 ? metadataName : metadataName[..tick];
    }

    public static TypeKind KindOf(TypeDefinition type)
    {
        if (type.IsInterface)
        {
            return TypeKind.Interface;
        }

        if (type.IsEnum)
        {
            return TypeKind.Enum;
        }

        if (type.BaseType?.FullName == "System.MulticastDelegate")
        {
            return TypeKind.Delegate;
        }

        if (type.IsValueType)
        {
            return TypeKind.Struct;
        }

        return type.IsAbstract && type.IsSealed ? TypeKind.Static : TypeKind.Class;
    }

    /// <summary>
    /// The name of a type with its own type parameters, for example <c>Box&lt;T&gt;</c>.
    /// </summary>
    public static string NameOf(TypeDefinition type) => NameOf(type, variance: false);

    /// <summary>
    /// The C# header of a type.
    /// </summary>
    public static string Declaration(TypeDefinition type)
    {
        var text = new StringBuilder(Visibility(type)).Append(' ');
        var kind = KindOf(type);
        if (kind == TypeKind.Delegate && type.Methods.FirstOrDefault(m => m.Name == "Invoke") is { } invoke)
        {
            return text.Append("delegate ").Append(ReturnTypeOf(invoke)).Append(' ').Append(NameOf(type, variance: true))
                .Append('(').Append(Parameters(invoke.Parameters, false)).Append(')').ToString();
        }

        text.Append(kind switch
        {
            TypeKind.Interface => "interface ",
            TypeKind.Enum => "enum ",
            TypeKind.Static => "static class ",
            TypeKind.Struct => (Has(type, _attributes + "IsReadOnlyAttribute") ? "readonly " : string.Empty)
                + (Has(type, _attributes + "IsByRefLikeAttribute") ? "ref " : string.Empty) + "struct ",
            _ => (type.IsAbstract ? "abstract " : type.IsSealed ? "sealed " : string.Empty) + "class "
        });
        text.Append(NameOf(type, variance: true));

        var bases = new List<string>();
        if (kind == TypeKind.Enum)
        {
            var underlying = type.Fields.FirstOrDefault(f => !f.IsStatic)?.FieldType;
            if (underlying is not null && underlying.FullName != "System.Int32")
            {
                bases.Add(TypeName(underlying));
            }
        }
        else
        {
            if (kind == TypeKind.Class && type.BaseType is { } baseType && baseType.FullName != "System.Object")
            {
                bases.Add(TypeName(baseType));
            }

            bases.AddRange(type.Interfaces.Select(i => TypeName(i.InterfaceType)));
        }

        if (bases.Count > 0)
        {
            text.Append(" : ").AppendJoin(", ", bases);
        }

        return text.ToString();
    }

    /// <summary>
    /// The name a search finds a method by: the last part of the name of an explicit interface implementation.
    /// </summary>
    public static string SearchName(MethodDefinition method) => IsExplicit(method) ? method.Overrides[0].Name : method.Name;

    public static string Method(MethodDefinition method)
    {
        var text = new StringBuilder();
        var owner = method.DeclaringType;
        if (method.IsConstructor)
        {
            text.Append(method.IsStatic ? "static" : Visibility(method)).Append(' ').Append(Identifier(owner.Name));
        }
        else
        {
            var isExplicit = IsExplicit(method);
            if (!isExplicit && !owner.IsInterface)
            {
                text.Append(Visibility(method)).Append(' ');
            }

            text.Append(Modifiers(method)).Append(ReturnTypeOf(method)).Append(' ');
            text.Append(isExplicit ? TypeName(method.Overrides[0].DeclaringType) + "." + method.Overrides[0].Name : method.Name);
            text.Append(Generics(method.GenericParameters, variance: false));
        }

        var extension = method.IsStatic && Has(method, _attributes + "ExtensionAttribute");

        return text.Append('(').Append(Parameters(method.Parameters, extension)).Append(')').ToString();
    }

    public static string Field(FieldDefinition field)
    {
        if (field.DeclaringType.IsEnum && field.IsLiteral)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{field.Name} = {field.Constant}");
        }

        var access = field.Attributes & FieldAttributes.FieldAccessMask;
        var text = new StringBuilder(access switch
        {
            FieldAttributes.Public => "public",
            FieldAttributes.Family => "protected",
            FieldAttributes.Assembly => "internal",
            FieldAttributes.FamORAssem => "protected internal",
            FieldAttributes.FamANDAssem => "private protected",
            _ => "private"
        }).Append(' ');

        var type = field.FieldType;
        if (field.IsLiteral)
        {
            text.Append("const ");
        }
        else
        {
            if (field.IsStatic)
            {
                text.Append("static ");
            }

            if (field.IsInitOnly)
            {
                text.Append("readonly ");
            }
            else if (type is RequiredModifierType { ModifierType.FullName: _attributes + "IsVolatile" })
            {
                text.Append("volatile ");
            }
        }

        return text.Append(TypeName(type)).Append(' ').Append(field.Name).ToString();
    }

    public static string Property(PropertyDefinition property)
    {
        var getter = property.GetMethod;
        var setter = property.SetMethod;
        var main = getter is null || (setter is not null && Rank(setter) > Rank(getter)) ? setter : getter;
        var text = new StringBuilder();
        var isExplicit = main is not null && IsExplicit(main);
        if (main is not null)
        {
            if (!isExplicit && !property.DeclaringType.IsInterface)
            {
                text.Append(Visibility(main)).Append(' ');
            }

            text.Append(Modifiers(main));
        }

        text.Append(TypeName(property.PropertyType)).Append(' ');
        text.Append(property.HasParameters ? "this[" + Parameters(property.Parameters, false) + "]" : property.Name);
        text.Append(" {");
        Accessor(getter, "get");
        Accessor(setter, setter?.ReturnType is RequiredModifierType { ModifierType.FullName: _attributes + "IsExternalInit" } ? "init" : "set");

        return text.Append(" }").ToString();

        void Accessor(MethodDefinition? accessor, string keyword)
        {
            if (accessor is null)
            {
                return;
            }

            text.Append(' ');
            if (main is not null && Rank(accessor) < Rank(main) && !isExplicit)
            {
                text.Append(Visibility(accessor)).Append(' ');
            }

            text.Append(keyword).Append(';');
        }
    }

    public static string Event(EventDefinition @event)
    {
        var main = @event.AddMethod ?? @event.RemoveMethod;
        var text = new StringBuilder();
        if (main is not null)
        {
            if (!IsExplicit(main) && !@event.DeclaringType.IsInterface)
            {
                text.Append(Visibility(main)).Append(' ');
            }

            text.Append(Modifiers(main));
        }

        return text.Append("event ").Append(TypeName(@event.EventType)).Append(' ').Append(@event.Name).ToString();
    }

    /// <summary>
    /// A type as C# writes it, without namespaces: keywords, <c>?</c>, arrays, type arguments and enclosing types.
    /// </summary>
    public static string TypeName(TypeReference type)
    {
        switch (type)
        {
            case RequiredModifierType required:
                return TypeName(required.ElementType);
            case OptionalModifierType optional:
                return TypeName(optional.ElementType);
            case PinnedType pinned:
                return TypeName(pinned.ElementType);
            case ByReferenceType reference:
                return "ref " + TypeName(reference.ElementType);
            case PointerType pointer:
                return TypeName(pointer.ElementType) + "*";
            case ArrayType:
                // C# writes the ranks of an array of arrays from the outside in, after the element type.
                var ranks = new StringBuilder();
                var element = type;
                while (element is ArrayType array)
                {
                    ranks.Append('[').Append(',', array.Rank - 1).Append(']');
                    element = array.ElementType;
                }

                return TypeName(element) + ranks;
            case GenericParameter parameter:
                return parameter.Name;
            case GenericInstanceType { ElementType.FullName: "System.Nullable`1" } nullable:
                return TypeName(nullable.GenericArguments[0]) + "?";
            case GenericInstanceType instance:
                return NamedType(instance.ElementType, instance.GenericArguments);
            default:
                return Keyword(type) ?? NamedType(type, null);
        }
    }

    private static string NameOf(TypeDefinition type, bool variance)
    {
        // A nested type repeats the parameters of its enclosing types; only the ones it adds are written.
        var inherited = type.DeclaringType?.GenericParameters.Count ?? 0;

        return Identifier(type.Name) + Generics(type.GenericParameters.Skip(inherited), variance);
    }

    private static string NamedType(TypeReference type, Collection<TypeReference>? arguments)
    {
        var chain = new Stack<TypeReference>();
        for (var current = type; current is not null; current = current.DeclaringType)
        {
            chain.Push(current);
        }

        var text = new StringBuilder();
        var used = 0;
        foreach (var part in chain)
        {
            if (text.Length > 0)
            {
                text.Append('.');
            }

            text.Append(Identifier(part.Name));
            var tick = part.Name.IndexOf('`', StringComparison.Ordinal);
            if (arguments is null || tick < 0 || !int.TryParse(part.Name.AsSpan(tick + 1), CultureInfo.InvariantCulture, out var arity) || used + arity > arguments.Count)
            {
                continue;
            }

            text.Append('<').AppendJoin(", ", arguments.Skip(used).Take(arity).Select(TypeName)).Append('>');
            used += arity;
        }

        return text.ToString();
    }

    private static string? Keyword(TypeReference type) => type.Namespace != "System" || type.DeclaringType is not null
        ? null
        : type.Name switch
        {
            "Void" => "void",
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
            _ => null
        };

    private static string ReturnTypeOf(MethodDefinition method) => TypeName(method.ReturnType);

    private static string Generics(IEnumerable<GenericParameter> parameters, bool variance)
    {
        var names = parameters.Select(p => (variance && p.IsCovariant ? "out " : variance && p.IsContravariant ? "in " : string.Empty) + p.Name).ToList();

        return names.Count == 0 ? string.Empty : "<" + string.Join(", ", names) + ">";
    }

    private static string Parameters(Collection<ParameterDefinition> parameters, bool extension)
    {
        var text = new StringBuilder();
        for (var i = 0; i < parameters.Count; i++)
        {
            var parameter = parameters[i];
            if (i > 0)
            {
                text.Append(", ");
            }
            else if (extension)
            {
                text.Append("this ");
            }

            if (Has(parameter, "System.ParamArrayAttribute"))
            {
                text.Append("params ");
            }

            var type = parameter.ParameterType;
            while (type is IModifierType modified)
            {
                type = modified.ElementType;
            }

            if (type is ByReferenceType reference)
            {
                text.Append(parameter is { IsOut: true, IsIn: false } ? "out " : parameter.IsIn ? "in " : "ref ");
                type = reference.ElementType;
            }

            text.Append(TypeName(type));
            if (parameter.Name.Length > 0)
            {
                text.Append(' ').Append(parameter.Name);
            }
        }

        return text.ToString();
    }

    private static bool IsExplicit(MethodDefinition method) => method.HasOverrides && method.Name.Contains('.', StringComparison.Ordinal) && !method.IsConstructor;

    private static string Modifiers(MethodDefinition method)
    {
        var text = string.Empty;
        if (method.IsStatic)
        {
            text = "static ";
        }
        else if (!method.DeclaringType.IsInterface && !IsExplicit(method))
        {
            if (method.IsAbstract)
            {
                text = method.IsNewSlot ? "abstract " : "abstract override ";
            }
            else if (method.IsVirtual && !method.IsNewSlot)
            {
                text = method.IsFinal ? "sealed override " : "override ";
            }
            else if (method.IsVirtual && !method.IsFinal)
            {
                text = "virtual ";
            }
        }

        return method.IsPInvokeImpl || method.IsInternalCall ? text + "extern " : text;
    }

    private static int Rank(MethodDefinition method) => (method.Attributes & MethodAttributes.MemberAccessMask) switch
    {
        MethodAttributes.Public => 5,
        MethodAttributes.FamORAssem => 4,
        MethodAttributes.Family => 3,
        MethodAttributes.Assembly => 2,
        MethodAttributes.FamANDAssem => 1,
        _ => 0
    };

    private static string Visibility(MethodDefinition method) => Rank(method) switch
    {
        5 => "public",
        4 => "protected internal",
        3 => "protected",
        2 => "internal",
        1 => "private protected",
        _ => "private"
    };

    private static string Visibility(TypeDefinition type) => (type.Attributes & TypeAttributes.VisibilityMask) switch
    {
        TypeAttributes.Public or TypeAttributes.NestedPublic => "public",
        TypeAttributes.NestedFamily => "protected",
        TypeAttributes.NestedFamORAssem => "protected internal",
        TypeAttributes.NestedFamANDAssem => "private protected",
        TypeAttributes.NestedPrivate => "private",
        _ => "internal"
    };

    private static bool Has(ICustomAttributeProvider target, string attribute) =>
        target.HasCustomAttributes && target.CustomAttributes.Any(a => a.AttributeType.FullName == attribute);
}
