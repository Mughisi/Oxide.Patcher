using System.Collections.Immutable;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Authoring.Compiling;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Authoring.Importing;

/// <summary>
/// The instructions, locals and protected blocks of a compiled snippet, rewritten for the game method but not yet in it.
/// </summary>
/// <remarks>
/// <para>
/// <c>this</c> and the parameters are those of the game method, a parameter that stands for a local is the address of that local, and "carry on with
/// the game's code" is a jump to the instruction behind the code, or nothing at the end of it. A captured local is a field of what a local holds.
/// </para>
/// <para>
/// Branches have their long form, which is right at any distance.
/// </para>
/// </remarks>
internal sealed class SnippetCopy
{
    private readonly ILWeaver _weaver;
    private readonly MethodDefinition _method;
    private readonly MethodDefinition _snippet;
    private readonly ImmutableArray<SnippetLocal> _locals;
    private readonly Instruction? _next;
    private readonly bool _replacesBody;
    private readonly MemberImporter _members;

    // What stands for each instruction of the snippet; the instruction behind the code for one that was left out at the end.
    private readonly Dictionary<Instruction, Instruction> _copies = [];

    // The captured locals, by their place in the list, and what the instructions that use them become.
    private readonly Dictionary<int, CapturedField> _captured = [];
    private readonly Dictionary<Instruction, Instruction[]> _planned = [];
    private readonly List<SnippetLocal> _heldByReference = [];
    private readonly SortedSet<int> _usedParameters = [];

    private string? _problem;

    private SnippetCopy(ILWeaver weaver, MethodDefinition method, MethodDefinition snippet, ImmutableArray<SnippetLocal> locals, Instruction? next, bool replacesBody)
    {
        _weaver = weaver;
        _method = method;
        _snippet = snippet;
        _locals = locals;
        _next = next;
        _replacesBody = replacesBody;
        _members = new MemberImporter(method.Module, snippet.Module);
    }

    /// <summary>
    /// The instructions, in order; none when the code does nothing.
    /// </summary>
    public List<Instruction> Instructions { get; } = [];

    /// <summary>
    /// The new locals; they have to be added behind those the weaver had when the copy was made, or be the only ones in a new body.
    /// </summary>
    public List<VariableDefinition> Variables { get; } = [];

    /// <summary>
    /// The protected blocks, inner ones first.
    /// </summary>
    public List<ExceptionHandler> Handlers { get; } = [];

    /// <summary>
    /// The captured locals the code uses that live in an object the game's code has to create first.
    /// </summary>
    public IReadOnlyList<SnippetLocal> HeldByReference => _heldByReference;

    /// <summary>
    /// The parameters of the game method the code uses, by their index.
    /// </summary>
    public IReadOnlyCollection<int> UsedParameters => _usedParameters;

    /// <summary>
    /// Whether the code can end the game method.
    /// </summary>
    public bool Returns => Instructions.Exists(instruction => instruction.OpCode.Code is Code.Ret);

    /// <summary>
    /// Whether the code can carry on with the instruction behind it.
    /// </summary>
    public bool GoesOn => _snippet.Body.Instructions.Any(IsMarker);

    /// <summary>
    /// Whether the code has a jump to an instruction of its own at or in front of the jump.
    /// </summary>
    public bool JumpsBack
    {
        get
        {
            var passed = new HashSet<Instruction>();
            foreach (var instruction in Instructions)
            {
                passed.Add(instruction);
                if (instruction.Operand switch { Instruction target => passed.Contains(target), Instruction[] table => table.Any(passed.Contains), _ => false })
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Why the code cannot be used, or null; with a problem the rest has no meaning.
    /// </summary>
    public string? Problem => _problem ?? _members.Problem;

    /// <summary>
    /// Makes the copy. Neither the weaver nor the snippet is changed.
    /// </summary>
    /// <param name="weaver">The weaver of the game method.</param>
    /// <param name="method">The game method.</param>
    /// <param name="snippet">The compiled code.</param>
    /// <param name="locals">The locals the code was compiled with.</param>
    /// <param name="next">The instruction of the game that will follow the code; null when the code will end the method, so that it cannot go on.</param>
    /// <param name="clearLocals">Whether the code can run again in one call, so that its locals may hold old values.</param>
    /// <param name="replacesBody">Whether the code becomes the whole body, without the locals the method has now.</param>
    public static SnippetCopy Make(ILWeaver weaver, MethodDefinition method, MethodDefinition snippet, ImmutableArray<SnippetLocal> locals, Instruction? next, bool clearLocals,
        bool replacesBody = false)
    {
        var copy = new SnippetCopy(weaver, method, snippet, locals, next, replacesBody);
        copy._problem = copy.CheckParameters();
        if (copy.Problem is null)
        {
            copy.Variables.AddRange(snippet.Body.Variables.Select(variable => new VariableDefinition(copy._members.Import(variable.VariableType))));
            copy.PlanCaptured();
            copy.CopyInstructions();
            if (copy.Problem is not null)
            {
                return copy;
            }

            copy.Link();
            if (clearLocals)
            {
                copy.ClearLocals();
            }
        }

        return copy;
    }

    private int FirstVariable => _replacesBody ? 0 : _weaver.Variables.Count;

    private static bool IsMarker(Instruction instruction) =>
        instruction.Operand is MethodReference { DeclaringType: TypeDefinition { Name: SnippetWrapper.MarkerName } };

    private static bool LoadsFromAddress(Instruction instruction) => instruction.OpCode.Code is (>= Code.Ldind_I1 and <= Code.Ldind_Ref) or Code.Ldobj;

    private static bool StoresToAddress(Instruction instruction) => instruction.OpCode.Code is Code.Stobj or (>= Code.Stind_Ref and <= Code.Stind_R8) or Code.Stind_I;

    private static Instruction Address(int index, VariableDefinition variable) => Instruction.Create(index <= byte.MaxValue ? OpCodes.Ldloca_S : OpCodes.Ldloca, variable);

    /// <summary>
    /// Checks that the parameters of the snippet stand for what the method has.
    /// </summary>
    private string? CheckParameters()
    {
        var first = _method.Parameters.Count;
        if (_snippet.HasThis != _method.HasThis || _snippet.Parameters.Count != first + _locals.Length)
        {
            return "The code was compiled for another method or with other locals.";
        }

        // A new body has none of these locals; one the code uses is refused where it is used.
        for (var i = 0; i < _locals.Length && !_replacesBody; i++)
        {
            var local = _locals[i];
            if (local.Index < 0 || local.Index >= _weaver.Variables.Count)
            {
                return $"The local '{local.Name}' is not in the method: it has no local number {local.Index}.";
            }

            var actual = CSharpTypeName.WithoutModifiers(_weaver.Variables[local.Index].VariableType);
            var expected = (_snippet.Parameters[first + i].ParameterType as ByReferenceType)?.ElementType;
            var place = $"local number {local.Index}";
            if (local.Field is not null)
            {
                if (CapturedField.Find(actual, local.Field) is not { } field)
                {
                    return $"The local '{local.Name}' is not the one the code was compiled for: {place} is a {actual.FullName}, which has no field '{local.Field}'.";
                }

                _captured.Add(i, field);
                actual = field.Type;
                place = $"the field '{local.Field}' of {place}";
            }

            if (expected is null || !MemberImporter.Same(expected, actual))
            {
                return $"The local '{local.Name}' is not the one the code was compiled for: {place} is a {actual.FullName}, not a {expected?.FullName}.";
            }
        }

        return null;
    }

    private void CopyInstructions()
    {
        var source = _snippet.Body.Instructions;
        var targets = Targets();
        for (var i = 0; i < source.Count; i++)
        {
            var current = source[i];

            // An instruction that is also reached from elsewhere cannot be merged into the one in front of it.
            var following = i + 1 < source.Count && !targets.Contains(source[i + 1]) ? source[i + 1] : null;
            if (_planned.TryGetValue(current, out var planned))
            {
                // Nothing for one that the instruction in front of it does as well.
                if (planned.Length > 0)
                {
                    Add(current, planned[0]);
                    Instructions.AddRange(planned[1..]);
                }
            }
            else if (IsMarker(current))
            {
                if (_next is null)
                {
                    Refuse("The code can run past its end, where nothing of the method is left: it has to return or throw on every path.");

                    return;
                }

                Add(current, Instruction.Create(OpCodes.Br, _next));
                if (following?.OpCode.Code is Code.Ret)
                {
                    i++;
                }
            }
            else if (LocalOf(current) is { } local && current.OpCode.Code is not (Code.Starg or Code.Starg_S) && following is not null && LoadsFromAddress(following))
            {
                Add(current, _replacesBody ? RefuseLocal(local) : ILWeaver.Ldloc_n(local.Index));
                i++;
            }
            else
            {
                Add(current, Translate(current));
            }
        }

        if (_next is not null && Instructions.Count > 0 && Instructions[^1].Operand == _next)
        {
            _copies[source.Last(IsMarker)] = _next;
            Instructions.RemoveAt(Instructions.Count - 1);
        }
    }

    /// <summary>
    /// Decides what the instructions that use a captured local become: it is read with <c>ldfld</c> and written with <c>stfld</c>, as in the game's own
    /// code, and its address is taken only for what needs one.
    /// </summary>
    private void PlanCaptured()
    {
        if (_captured.Count == 0 || _replacesBody)
        {
            return;
        }

        var source = _snippet.Body.Instructions;
        var values = new StackValues(_snippet, source, _snippet.Body.ExceptionHandlers);
        var targets = Targets();
        for (var i = 0; i < source.Count; i++)
        {
            var load = source[i];
            if (load.OpCode.Code is Code.Starg or Code.Starg_S or Code.Ldarga or Code.Ldarga_S
                || ParameterIndexOf(load) is not { } parameter
                || !_captured.TryGetValue(parameter - _method.Parameters.Count, out var captured))
            {
                continue;
            }

            var local = _locals[parameter - _method.Parameters.Count];
            var field = captured.In(_method.Module);
            if (!captured.IsHeldByValue && !_heldByReference.Contains(local))
            {
                _heldByReference.Add(local);
            }

            // The object, or the struct itself.
            Instruction Holder() => captured.IsHeldByValue ? Address(local.Index, _weaver.Variables[local.Index]) : ILWeaver.Ldloc_n(local.Index);

            bool IsReadAt(int position) => position < source.Count && !targets.Contains(source[position]) && LoadsFromAddress(source[position]);

            // The position of the instruction that stores through the address, when it is one.
            int? StoreOf((int User, int Above, bool IsCertain)? use) =>
                use is { Above: 1, IsCertain: true, User: var user } && StoresToAddress(source[user]) ? user : null;

            var height = values.Depth(i);
            var found = values.Find(i, height);
            if (IsReadAt(i + 1))
            {
                _planned.Add(load, [Holder(), Instruction.Create(OpCodes.Ldfld, field)]);
                _planned.Add(source[i + 1], []);
            }
            else if (StoreOf(found) is { } store)
            {
                _planned.Add(load, [Holder()]);
                _planned.Add(source[store], [Instruction.Create(OpCodes.Stfld, field)]);
            }
            else if (found is { User: var copy, IsCertain: true } && source[copy].OpCode.Code is Code.Dup && IsReadAt(copy + 1) && StoreOf(values.Find(copy, height)) is { } target)
            {
                // A compound assignment such as total += 1 copies the address: one for the read, one for the write.
                _planned.Add(load, [Holder()]);
                _planned.Add(source[copy + 1], [Instruction.Create(OpCodes.Ldfld, field)]);
                _planned.Add(source[target], [Instruction.Create(OpCodes.Stfld, field)]);
            }
            else
            {
                _planned.Add(load, [Holder(), Instruction.Create(OpCodes.Ldflda, field)]);
            }
        }
    }

    private void Add(Instruction source, Instruction copy)
    {
        _copies.Add(source, copy);
        Instructions.Add(copy);
    }

    /// <summary>
    /// The instructions of the snippet that a jump or the edge of a protected block refers to.
    /// </summary>
    private HashSet<Instruction?> Targets()
    {
        var targets = new HashSet<Instruction?>();
        foreach (var instruction in _snippet.Body.Instructions)
        {
            switch (instruction.Operand)
            {
                case Instruction target:
                    targets.Add(target);
                    break;
                case Instruction[] table:
                    targets.UnionWith(table);
                    break;
            }
        }

        foreach (var handler in _snippet.Body.ExceptionHandlers)
        {
            targets.UnionWith([handler.TryStart, handler.TryEnd, handler.FilterStart, handler.HandlerStart, handler.HandlerEnd]);
        }

        return targets;
    }

    /// <summary>
    /// Makes one instruction. A jump still has its target in the snippet (<see cref="Link"/>).
    /// </summary>
    private Instruction Translate(Instruction source)
    {
        if (ParameterIndexOf(source) is { } parameter)
        {
            return TranslateArgument(source, parameter);
        }

        if (SnippetLocals.IndexOf(source) is { } local)
        {
            var index = FirstVariable + local;

            return SnippetLocals.IsAddress(source) ? Address(index, Variables[local]) : SnippetLocals.IsStore(source) ? ILWeaver.Stloc_n(index) : ILWeaver.Ldloc_n(index);
        }

        var copy = Instruction.Create(OpCodes.Nop);
        copy.OpCode = BranchForms.ToLong(source.OpCode);
        copy.Operand = source.Operand switch
        {
            TypeReference type => _members.Import(type),
            MethodReference method => _members.Import(method),
            FieldReference field => _members.Import(field),
            CallSite => Refuse("The code calls through a function pointer, which is not supported."),
            _ => source.Operand
        };

        return copy;
    }

    private Instruction TranslateArgument(Instruction source, int index)
    {
        var isLoad = source.OpCode.Code is not (Code.Ldarga or Code.Ldarga_S or Code.Starg or Code.Starg_S);
        if (index >= _method.Parameters.Count)
        {
            var local = _locals[index - _method.Parameters.Count];
            if (_replacesBody)
            {
                return RefuseLocal(local);
            }

            if (!isLoad)
            {
                Refuse($"The code makes the local '{local.Name}' refer to another variable, which is not supported.");
            }

            return Address(local.Index, _weaver.Variables[local.Index]);
        }

        if (index >= 0)
        {
            _usedParameters.Add(index);
        }

        var parameter = index < 0 ? _method.Body.ThisParameter : _method.Parameters[index];
        if (isLoad)
        {
            return ILWeaver.Ldarg(parameter);
        }

        var isShort = parameter.Sequence <= byte.MaxValue;
        var opCode = source.OpCode.Code is Code.Starg or Code.Starg_S ? (isShort ? OpCodes.Starg_S : OpCodes.Starg) : (isShort ? OpCodes.Ldarga_S : OpCodes.Ldarga);

        return Instruction.Create(opCode, parameter);
    }

    /// <summary>
    /// The number of the parameter an instruction uses, -1 for <c>this</c>, or null when it uses none.
    /// </summary>
    private int? ParameterIndexOf(Instruction instruction)
    {
        int? sequence = instruction.OpCode.Code switch
        {
            Code.Ldarg_0 => 0,
            Code.Ldarg_1 => 1,
            Code.Ldarg_2 => 2,
            Code.Ldarg_3 => 3,
            _ => (instruction.Operand as ParameterDefinition)?.Sequence
        };

        return _snippet.HasThis ? sequence - 1 : sequence;
    }

    private SnippetLocal? LocalOf(Instruction instruction) =>
        ParameterIndexOf(instruction) is { } index && index >= _method.Parameters.Count ? _locals[index - _method.Parameters.Count] : null;

    /// <summary>
    /// Points the jumps at the copies and makes the protected blocks.
    /// </summary>
    private void Link()
    {
        foreach (var copy in Instructions)
        {
            copy.Operand = copy.Operand switch
            {
                Instruction target when target != _next => _copies[target],
                Instruction[] table => Array.ConvertAll(table, target => _copies[target]),
                _ => copy.Operand
            };
        }

        // A block that runs to the end of the snippet ends at the game's next instruction.
        Instruction? Edge(Instruction? source) => source is null ? null : _copies[source];
        foreach (var handler in _snippet.Body.ExceptionHandlers)
        {
            Handlers.Add(new ExceptionHandler(handler.HandlerType)
            {
                CatchType = handler.CatchType is null ? null : _members.Import(handler.CatchType),
                TryStart = Edge(handler.TryStart),
                TryEnd = Edge(handler.TryEnd),
                FilterStart = Edge(handler.FilterStart),
                HandlerStart = Edge(handler.HandlerStart),
                HandlerEnd = Edge(handler.HandlerEnd) ?? _next
            });
        }
    }

    private void ClearLocals()
    {
        var clear = new List<Instruction>();
        foreach (var variable in SnippetLocals.UsedBeforeSet(_snippet.Body))
        {
            var copy = Variables[variable.Index];
            clear.Add(Address(FirstVariable + variable.Index, copy));
            clear.Add(Instruction.Create(OpCodes.Initobj, copy.VariableType));
        }

        Instructions.InsertRange(0, clear);
    }

    private Instruction RefuseLocal(SnippetLocal local)
    {
        Refuse($"The code uses the local '{local.Name}', which is gone together with the replaced body.");

        return Instruction.Create(OpCodes.Nop);
    }

    private object? Refuse(string problem)
    {
        _problem ??= problem;

        return null;
    }
}
