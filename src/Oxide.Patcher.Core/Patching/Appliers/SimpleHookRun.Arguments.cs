using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Patching.Appliers;

/// <summary>
/// Argument pushing and member chains of a Simple hook.
/// </summary>
internal sealed partial class SimpleHookRun
{
    /// <summary>
    /// Pushes the hook's arguments: one by one, or into a new array when the call takes one.
    /// </summary>
    private bool PushArguments()
    {
        var intoArray = _callHook!.Parameters[^1].ParameterType.IsArray;
        if (intoArray)
        {
            _weaver.Add(ILWeaver.Ldc_I4_n(_argumentCount));
            _weaver.Add(Instruction.Create(OpCodes.Newarr, _module.TypeSystem.Object));
        }

        for (var slot = 0; slot < _argumentCount; slot++)
        {
            if (intoArray)
            {
                _weaver.Add(Instruction.Create(OpCodes.Dup));
                _weaver.Add(ILWeaver.Ldc_I4_n(slot));
            }

            var pushed = _hook.ArgumentBehavior == ArgumentBehavior.UseArgumentString
                ? PushExpression(_expressions[slot])
                : PushImplicitArgument(slot);
            if (!pushed)
            {
                return false;
            }

            if (intoArray)
            {
                _weaver.Add(Instruction.Create(OpCodes.Stelem_Ref));
            }
        }

        return true;
    }

    /// <summary>
    /// The <c>None</c>, <c>JustThis</c>, <c>JustParams</c> and <c>All</c> behaviors: this (unless static), then every parameter that is not <c>out</c>.
    /// </summary>
    private bool PushImplicitArgument(int slot)
    {
        var includeThis = _hook.ArgumentBehavior is ArgumentBehavior.All or ArgumentBehavior.JustThis && !_method.IsStatic;
        if (includeThis)
        {
            if (slot == 0)
            {
                _weaver.Add(ILWeaver.Ldarg(null));

                return true;
            }

            slot--;
        }

        var parameter = _method.Parameters.Where(p => !p.IsOut).ElementAt(slot);
        _weaver.Add(ILWeaver.Ldarg(parameter));
        PushValueTail(parameter.ParameterType);

        return true;
    }

    private bool PushExpression(ArgumentExpression expression)
    {
        switch (expression.Kind)
        {
            case ArgumentKind.Null:
                _weaver.Add(Instruction.Create(OpCodes.Ldnull));

                return true;

            case ArgumentKind.This:
                _weaver.Add(_method.IsStatic ? Instruction.Create(OpCodes.Ldnull) : ILWeaver.Ldarg(null));

                return expression.Members.IsEmpty || PushMembers(_method.DeclaringType, expression);

            case ArgumentKind.True:
            case ArgumentKind.False:
                _weaver.Add(Instruction.Create(expression.Kind == ArgumentKind.True ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                _weaver.Add(Instruction.Create(OpCodes.Box, _module.TypeSystem.Boolean));

                return true;

            case ArgumentKind.Parameter:
                {
                    var parameter = _method.Parameters[expression.Index];
                    _weaver.Add(ILWeaver.Ldarg(parameter));

                    return PushLoaded(parameter.ParameterType, expression);
                }

            case ArgumentKind.Local:
                {
                    if (expression.Index >= _weaver.Variables.Count)
                    {
                        return Fail(DiagnosticCodes.InvalidArgumentReference, $"Invalid variable '{expression.Text}': the method has {_weaver.Variables.Count} local variables.");
                    }

                    var variable = _weaver.Variables[expression.Index];
                    _weaver.Ldloc(variable);

                    return PushLoaded(variable.VariableType, expression);
                }

            case ArgumentKind.Result:
                {
                    // A hidden trick. Because IL listing starts from 1.
                    if (!_introducedLocals.TryGetValue(expression.Index - 1, out var index))
                    {
                        _weaver.Add(Instruction.Create(OpCodes.Ldnull));

                        return true;
                    }

                    var variable = _weaver.Variables[index];
                    _weaver.Ldloc(variable);

                    return PushLoaded(variable.VariableType, expression);
                }

            default:
                return Fail(DiagnosticCodes.InvalidArgumentToken, $"Unknown argument '{expression.Text}'.");
        }
    }

    /// <summary>
    /// Follows the member chain of an expression whose value is on the stack, or dereferences and boxes the value when there is none.
    /// </summary>
    private bool PushLoaded(TypeReference type, ArgumentExpression expression)
    {
        if (expression.Members.IsEmpty)
        {
            PushValueTail(type);

            return true;
        }

        var start = type.Resolve();
        if (start is null)
        {
            return Fail(DiagnosticCodes.InvalidArgumentReference, $"Invalid argument '{expression.Text}': the type {type.FullName} cannot be looked up for its members.");
        }

        return PushMembers(start, expression);
    }

    /// <summary>
    /// Dereferences a by-reference value and boxes a value type, so the value fits an object argument.
    /// </summary>
    private void PushValueTail(TypeReference type)
    {
        var element = type is ByReferenceType byReference ? byReference.ElementType : type;
        if (type.IsByReference)
        {
            _weaver.Add(Instruction.Create(OpCodes.Ldobj, element));
        }

        // A generic parameter is boxed too: a no-op for a reference type argument, required for a value type one.
        if (element.IsValueType || element is GenericParameter)
        {
            _weaver.Add(Instruction.Create(OpCodes.Box, element));
        }
    }

    /// <summary>
    /// Pushes a whole member chain, starting from a value of <paramref name="start"/>.
    /// </summary>
    private bool PushMembers(TypeDefinition start, ArgumentExpression expression)
    {
        TypeDefinition? current = start;
        TypeReference? last = null;
        foreach (var member in expression.Members)
        {
            if (!PushMember(ref current, member, out last))
            {
                return Fail(
                    DiagnosticCodes.InvalidArgumentReference,
                    $"Could not find the member '{member}' in any of the base classes or interfaces of '{start.Name}' (argument '{expression.Text}').");
            }
        }

        if (last is GenericParameter parameter && IsOwnGenericParameter(parameter))
        {
            // A generic parameter does not resolve to a definition, so `current` is null here. The box is a no-op for a reference type
            // argument and required for a value type one.
            _weaver.Add(Instruction.Create(OpCodes.Box, parameter));
        }
        else if (current is { IsValueType: true })
        {
            _weaver.Add(Instruction.Create(OpCodes.Box, Imported(current)));
        }

        return true;
    }

    /// <summary>
    /// True for a generic parameter of the hooked method's declaring type, which means the same in the method's body.
    /// A parameter of any other type would need that type's instantiation, which the chain does not track.
    /// </summary>
    private bool IsOwnGenericParameter(GenericParameter parameter) =>
        ReferenceEquals(parameter.Owner, _method.DeclaringType);

    /// <summary>
    /// The generic type that declares the hooked method, instantiated with its own parameters: how its members are referred to in its own methods.
    /// </summary>
    private GenericInstanceType OwnInstance()
    {
        var own = new GenericInstanceType(_method.DeclaringType);
        foreach (var parameter in _method.DeclaringType.GenericParameters)
        {
            own.GenericArguments.Add(parameter);
        }

        return own;
    }

    /// <summary>
    /// Whether <paramref name="type"/> is the generic type that declares the hooked method (its members are then referred to through <see cref="OwnInstance"/>).
    /// </summary>
    private bool IsOwnGenericType(TypeDefinition type) => ReferenceEquals(type, _method.DeclaringType) && type.HasGenericParameters;

    /// <summary>
    /// The reference to a field of <paramref name="declaring"/>: through the own instantiation when the declaring type is the hooked method's generic type, imported otherwise.
    /// </summary>
    private FieldReference FieldOf(TypeDefinition declaring, FieldDefinition field) =>
        IsOwnGenericType(declaring) ? new FieldReference(field.Name, field.FieldType, OwnInstance()) : Imported(field);

    /// <summary>
    /// The reference to a method of <paramref name="declaring"/>: through the own instantiation when the declaring type is the hooked method's generic type, imported otherwise.
    /// </summary>
    private MethodReference MethodOf(TypeDefinition declaring, MethodDefinition method) =>
        IsOwnGenericType(declaring)
            ? new MethodReference(method.Name, method.ReturnType, OwnInstance()) { HasThis = method.HasThis, ExplicitThis = method.ExplicitThis, CallingConvention = method.CallingConvention }
            : Imported(method);

    /// <summary>
    /// Pushes the member of one name: a field, property or parameterless method of the type, its interfaces or base types. The first match the hooked
    /// method may use and can read is taken; when there is none, the first match is kept, as the legacy tool did (Mono runs it).
    /// </summary>
    private bool PushMember(ref TypeDefinition? current, string target, out TypeReference? memberType)
    {
        memberType = null;
        if (current is null)
        {
            return false;
        }

        MemberCandidate? pick = null;
        foreach (var candidate in Candidates(current, target))
        {
            if ((pick is null || CanReplace(candidate, current)) && _access.Allows(candidate.Member, current))
            {
                pick = candidate;
                break;
            }

            pick ??= candidate;
        }

        if (pick is not { } chosen)
        {
            current = null;

            return false;
        }

        switch (chosen.Member)
        {
            case FieldDefinition field:
                _weaver.Add(Instruction.Create(OpCodes.Ldfld, FieldOf(chosen.Declaring, field)));
                memberType = field.FieldType;
                current = field.FieldType.Resolve();
                break;

            case PropertyDefinition property:
                _weaver.Add(Instruction.Create(OpCodes.Callvirt, MethodOf(chosen.Declaring, property.GetMethod)));
                memberType = property.PropertyType;
                current = property.PropertyType.Resolve();
                break;

            case MethodDefinition method:
                _weaver.Add(Instruction.Create(OpCodes.Callvirt, MethodOf(chosen.Declaring, method)));
                memberType = method.ReturnType;
                if (method.ReturnType.IsByReference)
                {
                    memberType = ((ByReferenceType)method.ReturnType).ElementType;
                    _weaver.Add(Instruction.Create(OpCodes.Ldobj, memberType));
                }

                current = method.ReturnType.Resolve();
                break;
        }

        return true;
    }

    /// <summary>
    /// Whether the instruction <see cref="PushMember"/> writes for a member is a valid read of it: an instance member without parameters, whose
    /// declaring type needs no type arguments the chain does not know. The address a property returns by reference is not loaded from. A method is called on a reference; for a struct its value is on the stack.
    /// </summary>
    private bool CanReplace(MemberCandidate candidate, TypeDefinition receiver)
    {
        if (candidate.Declaring.HasGenericParameters && !IsOwnGenericType(candidate.Declaring))
        {
            return false;
        }

        return candidate.Member switch
        {
            FieldDefinition field => !field.IsStatic,
            PropertyDefinition property => !receiver.IsValueType && !IsByReference(property.PropertyType) && property.GetMethod is { IsStatic: false, HasParameters: false },
            MethodDefinition method => !receiver.IsValueType && method is { IsStatic: false, HasParameters: false },
            _ => false,
        };
    }

    /// <summary>
    /// Whether a type is a reference, also behind a modifier: <c>ref readonly</c> is <c>T&amp; modreq(InAttribute)</c>, which Cecil does not call by reference itself.
    /// </summary>
    private static bool IsByReference(TypeReference type)
    {
        while (type is IModifierType modified)
        {
            type = modified.ElementType;
        }

        return type.IsByReference;
    }

    /// <summary>
    /// Every member a name can mean, in search order, which decides the one that is taken.
    /// </summary>
    private static IEnumerable<MemberCandidate> Candidates(TypeDefinition? type, string target)
    {
        while (type is not null)
        {
            if (target.Contains('(', StringComparison.Ordinal))
            {
                var split = target.Split('(');
                var arguments = split[1].TrimEnd(')').Split(',').Where(x => !string.IsNullOrEmpty(x)).ToArray();
                var method = type.Methods.FirstOrDefault(m => m.Name == split[0] && m.Parameters.Count == arguments.Length);
                if (method is not null)
                {
                    // A method that cannot be called (it is generic or has parameters) ends the search.
                    if (method.IsGenericInstance || method.HasGenericParameters || method.Parameters.Count > 0)
                    {
                        yield break;
                    }

                    yield return new MemberCandidate(type, method);
                }
            }

            if (type.IsClass && type.HasFields)
            {
                foreach (var field in type.Fields)
                {
                    if (string.Equals(field.Name, target, StringComparison.OrdinalIgnoreCase))
                    {
                        yield return new MemberCandidate(type, field);
                    }
                }
            }

            if (type.HasProperties)
            {
                foreach (var property in type.Properties)
                {
                    if (string.Equals(property.Name, target, StringComparison.OrdinalIgnoreCase) && property.GetMethod is not null)
                    {
                        yield return new MemberCandidate(type, property);
                    }
                }
            }

            if (type.HasInterfaces)
            {
                foreach (var implementation in type.Interfaces)
                {
                    foreach (var candidate in Candidates(implementation.InterfaceType.Resolve(), target))
                    {
                        yield return candidate;
                    }
                }
            }

            type = type.BaseType?.Resolve();
        }
    }

    /// <summary>
    /// A member a name can mean, and the type that declares it.
    /// </summary>
    private readonly record struct MemberCandidate(TypeDefinition Declaring, IMemberDefinition Member);

    private TypeReference Imported(TypeDefinition type) => type.Module == _module ? type : _module.ImportReference(type);

    private MethodReference Imported(MethodDefinition method) => method.Module == _module ? method : _module.ImportReference(method);

    private FieldReference Imported(FieldDefinition field) => field.Module == _module ? field : _module.ImportReference(field);
}
