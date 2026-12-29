using System.Globalization;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Oxide.Patcher.Assemblies;

/// <summary>
/// The operand text of <see cref="MethodListing"/>, spelled the way the <c>.opj</c> and the Modify hook applier read it.
/// </summary>
public static partial class MethodListing
{
    /// <summary>
    /// The assembly the Modify operands leave out when it is the one a type or parameter list is in.
    /// </summary>
    private const string _defaultAssembly = "mscorlib";

    private static string OperandText(Instruction instruction, Dictionary<Instruction, int> positions)
    {
        // Short forms (ldloc.0, ldarg.1, ldc.i4.5) carry their number in the name; Cecil may still fill the operand, which would repeat it.
        if (instruction.OpCode.OperandType == OperandType.InlineNone)
        {
            return string.Empty;
        }

        return instruction.Operand switch
        {
            null => string.Empty,
            Instruction target => "-> " + Position(target, positions),
            Instruction[] targets => "-> " + string.Join(", ", targets.Select(target => Position(target, positions))),
            string text => Quote(text),
            VariableDefinition variable => variable.Index.ToString(CultureInfo.InvariantCulture),
            ParameterDefinition parameter => parameter.Index < 0 ? "this" : parameter.Index.ToString(CultureInfo.InvariantCulture),
            FieldReference field => FieldText(field),
            MethodReference method => MethodText(method),
            TypeReference type => QualifiedType(type),
            CallSite site => site.FullName,
            float single => single.ToString("R", CultureInfo.InvariantCulture),
            double number => number.ToString("R", CultureInfo.InvariantCulture),
            IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
            var other => Convert.ToString(other, CultureInfo.InvariantCulture) ?? string.Empty,
        };
    }

    private static string Position(Instruction target, Dictionary<Instruction, int> positions) =>
        positions.TryGetValue(target, out var position) ? position.ToString(CultureInfo.InvariantCulture) : "?";

    /// <summary>
    /// A string in double quotes with the escapes of C#, so a newline or a quote in it cannot be mistaken for the end of the row.
    /// </summary>
    private static string Quote(string text)
    {
        var quoted = new StringBuilder(text.Length + 2).Append('"');
        foreach (var c in text)
        {
            switch (c)
            {
                case '"':
                    quoted.Append("\\\"");
                    break;
                case '\\':
                    quoted.Append("\\\\");
                    break;
                case '\n':
                    quoted.Append("\\n");
                    break;
                case '\r':
                    quoted.Append("\\r");
                    break;
                case '\t':
                    quoted.Append("\\t");
                    break;
                case '\0':
                    quoted.Append("\\0");
                    break;
                case < ' ':
                    quoted.Append(string.Create(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"));
                    break;
                default:
                    quoted.Append(c);
                    break;
            }
        }

        return quoted.Append('"').ToString();
    }

    /// <summary>
    /// <c>Assembly|Type|Field</c>; for a field of a generic type instance the type is written without its arguments, as the hook applier looks it up.
    /// </summary>
    private static string FieldText(FieldReference field) =>
        QualifiedType(field.DeclaringType is GenericInstanceType generic ? generic.ElementType : field.DeclaringType) + "|" + field.Name;

    /// <summary>
    /// <c>Assembly|Type|Method</c>, with <c>(parameter types)</c> when the type has more than one method of that name (or the type cannot be read to
    /// tell) and <c>[type arguments]</c> for a generic method instance. A generic type instance is written <c>Type`1[Assembly|Argument]</c>.
    /// </summary>
    private static string MethodText(MethodReference method)
    {
        var element = method is GenericInstanceMethod generic ? generic.ElementMethod : method;
        var text = new StringBuilder(QualifiedType(method.DeclaringType)).Append('|').Append(element.Name);
        if (method is GenericInstanceMethod instance)
        {
            text.Append('[').Append(string.Join(", ", instance.GenericArguments.Select(TypeArgument))).Append(']');
        }

        if (NeedsSignature(element, method is GenericInstanceMethod))
        {
            text.Append('(').Append(string.Join(", ", element.Parameters.Select(parameter => TypeArgument(parameter.ParameterType)))).Append(')');
        }

        return text.ToString();
    }

    /// <summary>
    /// True when the method name alone would not pick this method out of its type; a type that cannot be resolved is assumed to have overloads. For a generic
    /// instance the applier takes the first generic method of the name, so only generic methods count as overloads.
    /// </summary>
    private static bool NeedsSignature(MethodReference method, bool generic)
    {
        if (method is MethodDefinition definition)
        {
            return Candidates(definition.DeclaringType, definition.Name, generic) > 1;
        }

        try
        {
            var declaring = method.DeclaringType.Resolve();
            if (declaring is not null)
            {
                return Candidates(declaring, method.Name, generic) > 1;
            }
        }
        catch (AssemblyResolutionException)
        {
            // Not found where the project's assemblies are read from; the parameters are spelled out below.
        }

        return true;
    }

    private static int Candidates(TypeDefinition type, string name, bool generic) =>
        type.Methods.Count(other => other.Name == name && (!generic || other.HasGenericParameters));

    /// <summary>
    /// <c>Assembly|Type</c> of a type; generic arguments follow in brackets, arrays, references and pointers keep their marks. A generic parameter is <c>!0</c> or <c>!!0</c>.
    /// </summary>
    private static string QualifiedType(TypeReference type)
    {
        return type switch
        {
            GenericParameter parameter => (parameter.Type == GenericParameterType.Method ? "!!" : "!") + parameter.Position.ToString(CultureInfo.InvariantCulture),
            ArrayType array => QualifiedType(array.ElementType) + "[" + new string(',', Math.Max(array.Rank - 1, 0)) + "]",
            ByReferenceType byReference => QualifiedType(byReference.ElementType) + "&",
            PointerType pointer => QualifiedType(pointer.ElementType) + "*",
            GenericInstanceType generic => QualifiedType(generic.ElementType) + "[" + string.Join(", ", generic.GenericArguments.Select(TypeArgument)) + "]",
            // Required and optional modifiers and pinning wrap a type without changing which it is.
            TypeSpecification specification when specification is not FunctionPointerType => QualifiedType(specification.ElementType),
            FunctionPointerType pointer => pointer.FullName,
            _ => ScopeName(type) + "|" + type.FullName,
        };
    }

    /// <summary>
    /// A type inside a parameter list or a bracket: <c>Assembly|Type</c>, or just <c>Type</c> when it is in <c>mscorlib</c>, which is what the applier assumes.
    /// </summary>
    private static string TypeArgument(TypeReference type)
    {
        var text = QualifiedType(type);
        var prefix = _defaultAssembly + "|";

        return text.StartsWith(prefix, StringComparison.Ordinal) ? text[prefix.Length..] : text;
    }

    private static string ScopeName(TypeReference type) =>
        type.Scope switch
        {
            AssemblyNameReference assembly => assembly.Name,
            ModuleDefinition module => module.Assembly?.Name.Name ?? Path.GetFileNameWithoutExtension(module.Name),
            ModuleReference module => Path.GetFileNameWithoutExtension(module.Name),
            _ => string.Empty,
        };
}
