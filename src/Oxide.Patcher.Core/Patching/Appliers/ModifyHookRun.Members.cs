using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Patching.Appliers;

/// <summary>
/// The operands that name a member of an assembly: <c>Field</c> (<c>assembly|type|field</c>), <c>Method</c>
/// (<c>assembly|type|method</c>, with <c>(parameters)</c> and <c>[generic arguments]</c> after the name) and <c>Type</c>
/// (<c>assembly|type</c>, with <c>[generic arguments]</c>). Parameter types and generic arguments are written <c>assembly|type</c>, or just
/// <c>type</c> for <c>mscorlib</c>; several are separated by commas.
/// </summary>
internal sealed partial class ModifyHookRun
{
    private const string _defaultAssembly = "mscorlib";

    [GeneratedRegex(@"\(.*?\)|\[.*?\]")]
    private static partial Regex Tags();

    private bool TryCreateField(InstructionData data, out Instruction instruction)
    {
        var opCode = _opCode;
        instruction = null!;
        if (!TryConvert(data, Convert.ToString, out var text) || text is null)
        {
            return false;
        }

        var parts = text.Split('|');
        if (parts.Length < 3)
        {
            return Fail(DiagnosticCodes.InvalidInstructionOperand, Describe($"the Field operand '{text}' is not assembly|type|field."));
        }

        var typeName = parts[1];
        var fieldName = parts[2];

        // A field of the generic type the method belongs to is referred to through that type's own parameters.
        var declaring = _method.DeclaringType;
        if (_hook.TypeName == typeName && declaring.HasGenericParameters)
        {
            var own = declaring.Fields.FirstOrDefault(f => f.Name.Equals(fieldName, StringComparison.Ordinal));
            if (own is not null)
            {
                var ownType = new GenericInstanceType(declaring);
                foreach (var parameter in declaring.GenericParameters)
                {
                    ownType.GenericArguments.Add(parameter);
                }

                var ownReference = new FieldReference(own.Name, own.FieldType, ownType);

                return TryCreate(data, () => Instruction.Create(opCode, ownReference), out instruction);
            }
        }

        // The type of the hooked method is read from the assembly being patched, whatever assembly the operand names.
        TypeDefinition? type;
        if (_hook.TypeName == typeName)
        {
            type = _indexes.For(_context.Assembly).FindType(typeName);
            if (type is null)
            {
                return Fail(DiagnosticCodes.ReferenceResolutionFailed, Describe($"the type '{typeName}' could not be found in {_context.Assembly.Name.Name}."));
            }
        }
        else if (!TryGetType(parts[0], typeName, out type))
        {
            return false;
        }

        var field = type.Fields.FirstOrDefault(f => f.Name.Equals(fieldName, StringComparison.Ordinal));
        if (field is null)
        {
            return Fail(DiagnosticCodes.ReferenceResolutionFailed, Describe($"the Field '{fieldName}' could not be found in {type.FullName}."));
        }

        var reference = _module.ImportReference(new FieldReference(fieldName, field.FieldType, type));

        return TryCreate(data, () => Instruction.Create(opCode, reference), out instruction);
    }

    private bool TryCreateMethod(InstructionData data, out Instruction instruction)
    {
        var opCode = _opCode;
        instruction = null!;
        if (!TryConvert(data, Convert.ToString, out var text) || text is null)
        {
            return false;
        }

        var parts = SplitTopLevel(text);
        if (parts.Count < 3)
        {
            return Fail(DiagnosticCodes.InvalidInstructionOperand, Describe($"the Method operand '{text}' is not assembly|type|method."));
        }

        var member = string.Join('|', parts.Skip(2));
        if (!TryGetAssembly(parts[0], out var assembly) || !TryGetTypeReference(assembly, parts[1], out var methodType))
        {
            return false;
        }

        var resolvedType = methodType.Resolve();
        if (resolvedType is null)
        {
            return Fail(DiagnosticCodes.ReferenceResolutionFailed, Describe($"the type '{parts[1]}' could not be resolved."));
        }

        var start = member.IndexOf('(', StringComparison.Ordinal);
        var end = member.IndexOf(')', StringComparison.Ordinal);
        MethodDefinition? method;
        if (start >= 0 && end >= 0 && start < end)
        {
            var name = Tags().Replace(member, string.Empty).Trim();
            var signature = member.Substring(start + 1, end - start - 1);
            if (!TryParseTypeList(signature, allowEmpty: true, out var signatureTypes))
            {
                return false;
            }

            method = resolvedType.Methods.FirstOrDefault(m => IsOverload(m, name, signatureTypes));
        }
        else
        {
            var name = member;
            var position = name.IndexOf('[', StringComparison.Ordinal);
            if (position > 0)
            {
                name = name[..position];
            }

            method = resolvedType.Methods.FirstOrDefault(m => m.Name.Equals(name, StringComparison.Ordinal) && (position <= 0 || m.HasGenericParameters));
        }

        if (method is null)
        {
            return Fail(DiagnosticCodes.ReferenceResolutionFailed, Describe($"the Method '{member}' could not be found in {resolvedType.FullName}."));
        }

        MethodReference reference;
        var genericStart = member.IndexOf('[', StringComparison.Ordinal);
        var genericEnd = member.IndexOf(']', StringComparison.Ordinal);
        if (genericStart >= 0 && genericEnd >= 0 && genericStart < genericEnd)
        {
            if (!TryParseTypeList(member.Substring(genericStart + 1, genericEnd - genericStart - 1), allowEmpty: false, out var arguments))
            {
                return false;
            }

            var generic = new GenericInstanceMethod(method);
            foreach (var argument in arguments)
            {
                generic.GenericArguments.Add(argument);
            }

            reference = generic;
        }
        else if (methodType is GenericInstanceType typeInstance)
        {
            reference = InstanceMethod(method, typeInstance);
        }
        else
        {
            reference = method;
        }

        var imported = _module.ImportReference(reference);

        return TryCreate(data, () => Instruction.Create(opCode, imported), out instruction);
    }

    private bool TryCreateType(InstructionData data, out Instruction instruction)
    {
        var opCode = _opCode;
        instruction = null!;
        if (!TryConvert(data, Convert.ToString, out var text) || text is null)
        {
            return false;
        }

        var parts = SplitTopLevel(text);
        if (parts.Count < 2)
        {
            return Fail(DiagnosticCodes.InvalidInstructionOperand, Describe($"the Type operand '{text}' is not assembly|type."));
        }

        if (!TryGetType(parts[0], Tags().Replace(parts[1], string.Empty).Trim(), out var type))
        {
            return false;
        }

        TypeReference result = type;
        var start = parts[1].IndexOf('[', StringComparison.Ordinal);
        var end = parts[1].IndexOf(']', StringComparison.Ordinal);
        if (start >= 0 && end >= 0 && start < end)
        {
            if (!TryParseTypeList(parts[1].Substring(start + 1, end - start - 1), allowEmpty: false, out var arguments))
            {
                return false;
            }

            var generic = new GenericInstanceType(type);
            foreach (var argument in arguments)
            {
                generic.GenericArguments.Add(argument);
            }

            result = generic;
        }

        var imported = _module.ImportReference(result);

        return TryCreate(data, () => Instruction.Create(opCode, imported), out instruction);
    }

    /// <summary>
    /// Whether a method is the overload an operand names: same name and parameter count; a parameter that is not a generic instance must have the full name of the
    /// type written in the operand, and every parameter must have its simple name.
    /// </summary>
    private static bool IsOverload(MethodDefinition method, string name, List<TypeDefinition> signature)
    {
        if (!method.Name.Equals(name, StringComparison.Ordinal) || method.Parameters.Count != signature.Count)
        {
            return false;
        }

        for (var i = 0; i < method.Parameters.Count; i++)
        {
            var parameterType = method.Parameters[i].ParameterType;
            if (!parameterType.IsGenericInstance && !parameterType.FullName.Equals(signature[i].FullName, StringComparison.Ordinal))
            {
                return false;
            }

            if (!parameterType.Name.Equals(signature[i].Name, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A reference to <paramref name="method"/> as a member of the generic type instance <paramref name="declaring"/>, with the generic
    /// parameters of the type replaced by its arguments in the parameters and the return type. Built new: the definition is the assembly's own and stays as it is.
    /// </summary>
    private static MethodReference InstanceMethod(MethodDefinition method, GenericInstanceType declaring)
    {
        TypeReference Substitute(TypeReference type) =>
            type is GenericParameter { Type: GenericParameterType.Type } parameter && parameter.Position < declaring.GenericArguments.Count
                ? declaring.GenericArguments[parameter.Position]
                : type;

        var reference = new MethodReference(method.Name, method.ReturnType, declaring)
        {
            HasThis = method.HasThis,
            ExplicitThis = method.ExplicitThis,
            CallingConvention = method.CallingConvention,
        };
        foreach (var parameter in method.Parameters)
        {
            reference.Parameters.Add(new ParameterDefinition(parameter.Name, parameter.Attributes, Substitute(parameter.ParameterType)));
        }

        return reference;
    }

    /// <summary>
    /// The type named in a Method operand, or a generic instance of the type named before the first bracket when the text with its brackets is no type.
    /// </summary>
    private bool TryGetTypeReference(AssemblyDefinition assembly, string text, out TypeReference type)
    {
        type = null!;
        var direct = _indexes.For(assembly).FindType(text);
        if (direct is not null)
        {
            type = direct;

            return true;
        }

        var start = text.IndexOf('[', StringComparison.Ordinal);
        var end = text.IndexOf(']', StringComparison.Ordinal);
        if (start < 0 || end < 0 || start >= end)
        {
            return Fail(DiagnosticCodes.ReferenceResolutionFailed, Describe($"the Type '{text}' could not be found in {assembly.Name.Name}."));
        }

        var element = _indexes.For(assembly).FindType(text[..start]);
        if (element is null)
        {
            return Fail(DiagnosticCodes.ReferenceResolutionFailed, Describe($"the Type '{text[..start]}' could not be found in {assembly.Name.Name}."));
        }

        if (!TryParseTypeList(text.Substring(start + 1, end - start - 1), allowEmpty: false, out var arguments))
        {
            return false;
        }

        var generic = new GenericInstanceType(element);
        foreach (var argument in arguments)
        {
            generic.GenericArguments.Add(argument);
        }

        type = generic;

        return true;
    }

    /// <summary>
    /// Reads a comma separated list of <c>assembly|type</c> or <c>type</c> (of <c>mscorlib</c>) entries.
    /// </summary>
    private bool TryParseTypeList(string text, bool allowEmpty, out List<TypeDefinition> types)
    {
        types = [];
        if (allowEmpty && string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        foreach (var entry in text.Split(','))
        {
            var name = entry.Trim();
            var assembly = _defaultAssembly;
            if (name.Contains('|', StringComparison.Ordinal))
            {
                var split = name.Split('|');
                assembly = split[0].Trim();
                name = split[1].Trim();
            }

            if (!TryGetType(assembly, name, out var type))
            {
                return false;
            }

            types.Add(type);
        }

        return true;
    }

    /// <summary>
    /// Finds a type of a named assembly.
    /// </summary>
    private bool TryGetType(string assemblyName, string typeName, out TypeDefinition type)
    {
        type = null!;
        if (!TryGetAssembly(assemblyName, out var assembly))
        {
            return false;
        }

        var found = _indexes.For(assembly).FindType(typeName);
        if (found is null)
        {
            return Fail(DiagnosticCodes.ReferenceResolutionFailed, Describe($"the Type '{typeName}' could not be found in {assembly.Name.Name}."));
        }

        type = found;

        return true;
    }

    /// <summary>
    /// Finds an assembly by the name an operand gives it, with or without <c>.dll</c>. The assembly being patched and Oxide.Core are the ones
    /// the run already holds; others are read through the run's loader, which prefers the <c>_Original</c> copy.
    /// </summary>
    private bool TryGetAssembly(string name, out AssemblyDefinition assembly)
    {
        var simpleName = name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        if (string.Equals(simpleName, _context.Assembly.Name.Name, StringComparison.OrdinalIgnoreCase))
        {
            assembly = _context.Assembly;

            return true;
        }

        if (_context.Oxide is { } oxide && string.Equals(simpleName, oxide.Assembly.Name.Name, StringComparison.OrdinalIgnoreCase))
        {
            assembly = oxide.Assembly;

            return true;
        }

        var loaded = _context.Loader.LoadOriginal(simpleName + ".dll", null);
        if (loaded is null)
        {
            assembly = null!;

            return Fail(DiagnosticCodes.ReferenceResolutionFailed, Describe($"the assembly '{name}' could not be found or read."));
        }

        assembly = loaded;

        return true;
    }

    /// <summary>
    /// Splits at every <c>|</c> that is not inside brackets or parentheses, where assembly and type names of generic arguments and parameters sit.
    /// </summary>
    private static List<string> SplitTopLevel(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '[' or '(':
                    depth++;
                    break;
                case ']' or ')':
                    depth = Math.Max(0, depth - 1);
                    break;
                case '|' when depth == 0:
                    parts.Add(text[start..i]);
                    start = i + 1;
                    break;
            }
        }

        parts.Add(text[start..]);

        return parts;
    }
}
