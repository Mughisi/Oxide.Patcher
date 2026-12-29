using System.Collections.Immutable;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Patching.Appliers;

/// <summary>
/// One application of a Simple hook to one method. Instructions match the legacy tool, except where its output would be invalid on .NET or it threw
/// or ignored an error: a bad index, argument, member, overload or return mapping fails the hook.
/// </summary>
internal sealed partial class SimpleHookRun
{
    private readonly SimpleHook _hook;
    private readonly HookApplyContext _context;
    private readonly ILWeaver _weaver;
    private readonly MethodDefinition _method;
    private readonly ModuleDefinition _module;
    private readonly MemberAccess _access;

    // Local to this run: the weaver is shared by every hook of the method.
    private readonly Dictionary<int, int> _introducedLocals = [];

    private ImmutableArray<ArgumentExpression> _expressions = [];
    private ReturnMapping? _returnMapping;
    private string? _failure;
    private int _argumentCount;
    private int _injectionIndex;
    private int _bodyLength;
    private MethodDefinition? _callHook;

    public SimpleHookRun(SimpleHook hook, HookApplyContext context)
    {
        _hook = hook;
        _context = context;
        _weaver = context.Weaver;
        _method = context.Method;
        _module = _method.Module;
        _access = new MemberAccess(_method, context.Modifiers);
    }

    private bool Deprecated => _hook.Deprecation is not null;

    public HookResult Run()
    {
        if (!Prepare() || !Inject())
        {
            return new HookResult(_hook.Id, _hook.Name, HookOutcome.Failed, _failure ?? "The hook could not be applied.");
        }

        return new HookResult(_hook.Id, _hook.Name, HookOutcome.Applied, null);
    }

    /// <summary>
    /// Everything that can be checked before the first instruction is added.
    /// </summary>
    private bool Prepare()
    {
        if (_hook.ReturnBehavior == ReturnBehavior.ModifyRefArg)
        {
            return Fail(DiagnosticCodes.RetiredReturnBehavior, "The ModifyRefArg return behavior is retired and cannot be applied.");
        }

        if (!Enum.IsDefined(_hook.ReturnBehavior) || !Enum.IsDefined(_hook.ArgumentBehavior))
        {
            return Fail(DiagnosticCodes.UnsupportedHookConfiguration, "The hook has an argument or return behavior this patcher does not know.");
        }

        if (_hook.HookName is null || (_hook.Deprecation is { } notice && notice.ReplacementHook is null))
        {
            return Fail(DiagnosticCodes.UnsupportedHookConfiguration, "The hook has no hook name" + (_hook.HookName is null ? string.Empty : " for its replacement") + ", so there is nothing to pass to Oxide.Core.");
        }

        if (_context.Oxide is not { HasCallHook: true } oxide)
        {
            return Fail(DiagnosticCodes.OxideCoreUnavailable, "Oxide.Core.dll is missing or has no Oxide.Core.Interface.CallHook, so the hook cannot call it.");
        }

        if (!ParseArgumentString() || !ResolveInjectionIndex())
        {
            return false;
        }

        _bodyLength = _weaver.Instructions.Count;
        _argumentCount = CountArguments();
        if (!ValidateReferences())
        {
            return false;
        }

        _callHook = oxide.FindCallHook(_argumentCount, Deprecated);
        if (_callHook is null)
        {
            return Fail(
                DiagnosticCodes.CallHookOverloadMissing,
                $"Oxide.Core.Interface has no {(Deprecated ? "CallDeprecatedHook" : "CallHook")} overload for {_argumentCount} arguments, and no overload taking an array.");
        }

        return true;
    }

    private bool ParseArgumentString()
    {
        var text = _hook.ArgumentString;
        if (_hook.ArgumentBehavior == ArgumentBehavior.UseArgumentString)
        {
            // The argument part alone: a bad return mapping must not hide the arguments when the result is not taken from the string.
            var arrow = text?.IndexOf("=>", StringComparison.Ordinal) ?? -1;
            var parsed = ArgumentStringParser.Parse(arrow < 0 ? text : text![..arrow]);
            if (!parsed.Errors.IsEmpty)
            {
                ReportParseErrors(parsed.Errors);

                return false;
            }

            _expressions = parsed.Expressions;
        }

        // Only the mapping matters here: the argument part is ignored when the arguments do not come from the string.
        var mapping = ArgumentStringParser.ParseReturn(text);
        if (mapping.Errors.IsEmpty)
        {
            _returnMapping = mapping.Return;

            return true;
        }

        if (_hook.ReturnBehavior == ReturnBehavior.UseArgumentString)
        {
            ReportParseErrors(mapping.Errors);

            return false;
        }

        // The result is not taken from the string, so the mapping is not used: warn and carry on.
        foreach (var error in mapping.Errors)
        {
            _context.Diagnostics.Report(error with { Severity = Severity.Warning, Hook = _hook.Id, Assembly = _hook.AssemblyName, Message = $"Hook '{_hook.Name}': {error.Message} The mapping is ignored." });
        }

        return true;
    }

    private void ReportParseErrors(ImmutableArray<Diagnostic> errors)
    {
        foreach (var error in errors)
        {
            _context.Diagnostics.Report(error with { Hook = _hook.Id, Assembly = _hook.AssemblyName, Message = $"Hook '{_hook.Name}': {error.Message}" });
        }

        _failure = errors[0].Message + (errors.Length > 1 ? $" ({errors.Length - 1} more)" : string.Empty);
    }

    private bool ResolveInjectionIndex()
    {
        var resolution = InjectionIndexResolver.Resolve(_weaver, _method, _hook.IndexBase, _hook.InjectionIndex);
        if (!resolution.Succeeded)
        {
            return Fail(resolution.Code!, resolution.Message!);
        }

        _injectionIndex = resolution.Index;

        return true;
    }

    private int CountArguments()
    {
        switch (_hook.ArgumentBehavior)
        {
            case ArgumentBehavior.None:
                return 0;
            case ArgumentBehavior.UseArgumentString:
                return _expressions.Length;
            default:
                var includeParameters = _hook.ArgumentBehavior is ArgumentBehavior.All or ArgumentBehavior.JustParams;
                var includeThis = _hook.ArgumentBehavior is ArgumentBehavior.All or ArgumentBehavior.JustThis && !_method.IsStatic;

                return (includeThis ? 1 : 0) + (includeParameters ? _method.Parameters.Count(p => !p.IsOut) : 0);
        }
    }

    /// <summary>
    /// Checks what does not depend on the weaver's state: parameter indexes, <c>this</c> members in a static method, return targets.
    /// </summary>
    private bool ValidateReferences()
    {
        foreach (var expression in _expressions)
        {
            if (expression.Kind == ArgumentKind.Parameter && expression.Index >= _method.Parameters.Count)
            {
                return Fail(DiagnosticCodes.InvalidArgumentReference, $"Invalid argument '{expression.Text}': {_method.Name} has {_method.Parameters.Count} parameters.");
            }

            if (expression.Kind == ArgumentKind.This && _method.IsStatic && !expression.Members.IsEmpty)
            {
                return Fail(DiagnosticCodes.InvalidArgumentReference, $"Invalid argument '{expression.Text}': {_method.Name} is static and has no this.");
            }
        }

        if (_hook.ReturnBehavior == ReturnBehavior.UseArgumentString && _returnMapping is { } mapping)
        {
            if (mapping.Kind == ReturnTargetKind.Parameter && mapping.Index >= _method.Parameters.Count)
            {
                return Fail(DiagnosticCodes.InvalidArgumentReference, $"Invalid return mapping 'a{mapping.Index}': {_method.Name} has {_method.Parameters.Count} parameters.");
            }

            if (mapping.Kind == ReturnTargetKind.Return && _method.ReturnType.MetadataType == MetadataType.Void)
            {
                return Fail(DiagnosticCodes.InvalidArgumentReference, $"Invalid return mapping 'ret': {_method.Name} returns nothing.");
            }
        }

        return true;
    }

    /// <summary>
    /// Weaves the hook call, once the injection index has been checked.
    /// </summary>
    private bool Inject()
    {
        var oxide = _context.Oxide!;
        _weaver.Pointer = _injectionIndex;
        _weaver.OriginalPointer = _injectionIndex;
        var existing = _weaver.Instructions[_weaver.Pointer];
        InjectionRedirect.WarnWhenSwitchTarget(_weaver, existing, _hook, _context.Diagnostics);
        var jumps = BlockEdges.JumpsTo(_weaver, existing);

        // Introduce new locals from stack before injecting anything
        if (_hook.ArgumentBehavior == ArgumentBehavior.UseArgumentString)
        {
            IntroduceLocals();
        }

        VariableDefinition? hookExpireDate = null;
        Instruction? hookExpireDateAssignment = null;
        if (_hook.Deprecation is { } deprecation)
        {
            var dateTime = oxide.ImportDateTime(_module);
            var constructor = oxide.ImportDateTimeConstructor(_module);
            if (dateTime is null || constructor is null)
            {
                return Fail(DiagnosticCodes.CallHookOverloadMissing, "Oxide.Core.Interface has no CallDeprecatedHook overload.");
            }

            hookExpireDate = _weaver.AddVariable(dateTime, "hookExpireDate");
            hookExpireDateAssignment = _weaver.Add(Instruction.Create(OpCodes.Ldloca_S, hookExpireDate));
            _weaver.Add(Instruction.Create(OpCodes.Ldc_I4, deprecation.RemovalDate.Year));
            _weaver.Add(Instruction.Create(OpCodes.Ldc_I4_S, (sbyte)deprecation.RemovalDate.Month));
            _weaver.Add(Instruction.Create(OpCodes.Ldc_I4_S, (sbyte)deprecation.RemovalDate.Day));
            _weaver.Add(Instruction.Create(OpCodes.Call, constructor));
        }

        // Load the hook name
        var hookName = _weaver.Add(Instruction.Create(OpCodes.Ldstr, _hook.HookName));
        if (hookExpireDate is not null)
        {
            _weaver.Add(Instruction.Create(OpCodes.Ldstr, _hook.Deprecation!.ReplacementHook));
            _weaver.Add(Instruction.Create(OpCodes.Ldloc, hookExpireDate));
        }

        var firstInjected = hookExpireDateAssignment ?? hookName;
        if (!PushArguments())
        {
            return false;
        }

        // Call the CallHook or CallDeprecatedHook method with the correct amount of arguments
        var callTarget = oxide.ResolveCallHook(_module, _argumentCount, Deprecated);
        if (callTarget is null)
        {
            return Fail(DiagnosticCodes.CallHookOverloadMissing, "The CallHook overload disappeared.");
        }

        _weaver.Add(Instruction.Create(OpCodes.Call, callTarget));

        if (!DealWithReturnValue())
        {
            return false;
        }

        InjectionRedirect.RedirectBranches(_weaver, existing, firstInjected, _injectionIndex);
        InjectionRedirect.SettleBlocks(_weaver, existing, firstInjected, jumps, _hook, _context.Diagnostics);

        return true;
    }

    /// <summary>
    /// Stores the result of each call named by an <c>rN</c> argument in a new local, right after the call.
    /// </summary>
    private void IntroduceLocals()
    {
        foreach (var expression in _expressions)
        {
            if (expression.Kind != ArgumentKind.Result)
            {
                continue;
            }

            var index = expression.Index;
            if (index > 0)
            {
                index--; // A hidden trick. Because IL listing starts from 1.
            }

            // The weaver's length at the start of the hook: under ruling R4 the method body is still the vanilla one.
            if (index < 0 || index >= _bodyLength)
            {
                Warn($"Invalid callsite index {expression.Text} supplied for {_hook.HookName}; the argument is null.");
                continue;
            }

            var instruction = _weaver.Instructions[index];
            var type = instruction.Operand is MethodReference called ? called.ReturnType : null;
            if (type is null)
            {
                Warn($"Invalid callsite index {expression.Text} supplied for {_hook.HookName}: method call not found; the argument is null.");
                continue;
            }

            if (WithoutModifiers(type).MetadataType == MetadataType.Void)
            {
                Warn($"Invalid callsite index {expression.Text} supplied for {_hook.HookName}: the return type cannot be void; the argument is null.");
                continue;
            }

            if (type is GenericParameter parameter && ((MethodReference)instruction.Operand).DeclaringType is GenericInstanceType instance)
            {
                type = instance.GenericArguments[parameter.Position];
            }

            var variable = _introducedLocals.TryGetValue(index, out var existingIndex)
                ? _weaver.Variables[existingIndex]
                : _weaver.AddVariable(type);
            var next = index + (_weaver.Pointer - _weaver.OriginalPointer);
            _introducedLocals[index] = _weaver.Variables.Count - 1;
            _weaver.AddAfter(next++, Instruction.Create(OpCodes.Stloc_S, variable));
            _weaver.AddAfter(next, Instruction.Create(OpCodes.Ldloc_S, variable));
        }
    }

    /// <summary>
    /// The type without its optional and required modifiers, so that a <c>void modreq(...)</c> (an <c>init</c> accessor) counts as void.
    /// </summary>
    private static TypeReference WithoutModifiers(TypeReference type)
    {
        while (type is OptionalModifierType or RequiredModifierType)
        {
            type = ((TypeSpecification)type).ElementType;
        }

        return type;
    }

    /// <summary>
    /// Handles the value the hook returned as the return behaviour of the hook asks.
    /// </summary>
    private bool DealWithReturnValue()
    {
        var returnType = _method.ReturnType;
        switch (_hook.ReturnBehavior)
        {
            case ReturnBehavior.Continue:
                // Just discard the return value
                _weaver.Add(Instruction.Create(OpCodes.Pop));

                return true;

            case ReturnBehavior.ExitWhenNonNull or ReturnBehavior.ExitWhenValidType:
                ExitWhen(returnType);

                return true;

            case ReturnBehavior.UseArgumentString:
                return UseReturnMapping(returnType);

            default:
                return Fail(DiagnosticCodes.UnsupportedHookConfiguration, $"The return behavior {_hook.ReturnBehavior} is not supported.");
        }
    }

    private void ExitWhen(TypeReference returnType)
    {
        // Is there a return value or not?
        if (returnType.MetadataType == MetadataType.Void)
        {
            // If the hook returned something that was non-null, return
            var i = _weaver.Add(Instruction.Create(OpCodes.Ldnull));
            _weaver.Add(Instruction.Create(OpCodes.Beq_S, i.Next));
            _weaver.Add(Instruction.Create(OpCodes.Ret));
        }
        else if (_hook.ReturnBehavior == ReturnBehavior.ExitWhenNonNull && returnType.MetadataType == MetadataType.Boolean)
        {
            // Create variable
            var returnVariable = _weaver.AddVariable(_module.TypeSystem.Object, "returnvar");

            // Store the return value in it
            _weaver.Stloc(returnVariable);
            var i = _weaver.Ldloc(returnVariable);

            // Continue if null
            _weaver.Add(Instruction.Create(OpCodes.Brfalse_S, i.Next));

            // If it's boolean, return it - else return false
            _weaver.Ldloc(returnVariable);
            _weaver.Add(Instruction.Create(OpCodes.Isinst, _module.TypeSystem.Boolean));
            var i2 = Instruction.Create(OpCodes.Ldloc, returnVariable);
            _weaver.Add(Instruction.Create(OpCodes.Brtrue_S, i2));
            _weaver.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            _weaver.Add(Instruction.Create(OpCodes.Ret));
            _weaver.Add(i2);
            _weaver.Add(Instruction.Create(OpCodes.Unbox_Any, returnType));
            _weaver.Add(Instruction.Create(OpCodes.Ret));
        }
        else
        {
            ReturnWhenValidType(returnType);
        }
    }

    /// <summary>
    /// If the result is non-null and matches the return type, return it - else continue.
    /// </summary>
    private void ReturnWhenValidType(TypeReference returnType)
    {
        var returnVariable = _weaver.AddVariable(_module.TypeSystem.Object, "returnvar");
        _weaver.Stloc(returnVariable);
        _weaver.Ldloc(returnVariable);
        _weaver.Add(Instruction.Create(OpCodes.Isinst, returnType));
        var i = _weaver.Add(Instruction.Create(OpCodes.Ldnull));
        _weaver.Add(Instruction.Create(OpCodes.Beq_S, i.Next));
        _weaver.Ldloc(returnVariable);
        _weaver.Add(Instruction.Create(OpCodes.Unbox_Any, returnType));
        _weaver.Add(Instruction.Create(OpCodes.Ret));
    }

    private bool UseReturnMapping(TypeReference returnType)
    {
        switch (_returnMapping)
        {
            case { Kind: ReturnTargetKind.Local } local:
                {
                    if (local.Index >= _weaver.Variables.Count)
                    {
                        return Fail(DiagnosticCodes.InvalidArgumentReference, $"Invalid return mapping 'l{local.Index}': the method has {_weaver.Variables.Count} local variables.");
                    }

                    // Create variable and get the target variable
                    var returnVariable = _weaver.AddVariable(_module.TypeSystem.Object, "returnvar");
                    var target = _weaver.Variables[local.Index];

                    // Store the return value in it
                    _weaver.Stloc(returnVariable);
                    _weaver.Ldloc(returnVariable);

                    // If it's non-null and matches the variable type, store it in the target variable
                    _weaver.Add(Instruction.Create(OpCodes.Isinst, target.VariableType));
                    var i = _weaver.Add(Instruction.Create(OpCodes.Ldnull));
                    _weaver.Add(Instruction.Create(OpCodes.Beq_S, i.Next));
                    _weaver.Ldloc(returnVariable);
                    _weaver.Add(Instruction.Create(OpCodes.Unbox_Any, target.VariableType));
                    _weaver.Stloc(target);

                    return true;
                }

            case { Kind: ReturnTargetKind.Parameter } parameter:
                {
                    // Create variable and get the target parameter
                    var returnVariable = _weaver.AddVariable(_module.TypeSystem.Object, "returnvar");
                    var target = _method.Parameters[parameter.Index];
                    var targetType = target.ParameterType is ByReferenceType byReference ? byReference.ElementType : target.ParameterType;

                    // Store the return value in it
                    _weaver.Stloc(returnVariable);
                    _weaver.Ldloc(returnVariable);

                    // If it's non-null and matches the variable type, store it in the target parameter variable
                    var i = _weaver.Add(Instruction.Create(OpCodes.Isinst, targetType));
                    _weaver.Add(Instruction.Create(OpCodes.Brfalse_S, i.Next));
                    var throughAddress = target.ParameterType.IsByReference;
                    if (throughAddress)
                    {
                        _weaver.Add(ILWeaver.Ldarg(target));
                    }

                    _weaver.Ldloc(returnVariable);
                    _weaver.Add(Instruction.Create(OpCodes.Unbox_Any, targetType));
                    if (throughAddress)
                    {
                        _weaver.Add(Instruction.Create(OpCodes.Stobj, targetType));
                    }
                    else
                    {
                        _weaver.Starg(target);
                    }

                    return true;
                }

            case { Kind: ReturnTargetKind.Return }:
                // Create variable, store the return value in it
                ReturnWhenValidType(returnType);

                return true;

            default:
                // Not handled
                _weaver.Add(Instruction.Create(OpCodes.Pop));

                return true;
        }
    }

    private bool Fail(string code, string message)
    {
        _failure = message;
        _context.Diagnostics.Report(new Diagnostic(code, Severity.Error, $"Hook '{_hook.Name}': {message}", _hook.Id, _hook.AssemblyName));

        return false;
    }

    private void Warn(string message) =>
        _context.Diagnostics.Report(new Diagnostic(DiagnosticCodes.InvalidCallsite, Severity.Warning, $"Hook '{_hook.Name}': {message}", _hook.Id, _hook.AssemblyName));
}
