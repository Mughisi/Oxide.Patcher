using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Oxide.Patcher.Authoring.Importing;

/// <summary>
/// Which locals each instruction of a piece of code reads and sets. A local whose address is taken is used by the instruction that takes the address
/// from the stack; when it is not certain that this sets the local, it counts as
/// reading it, and where it could be what gives the local its value also as possibly setting it.
/// </summary>
/// <remarks>
/// A captured local that lives in an object of a class the compiler made is followed by the field of that class, whichever reference leads to the
/// object: a new object does not give it a value. Running or handing out a method of the class reads all of them. One that lives in a struct is a field
/// of the local that holds the struct.
/// </remarks>
internal sealed class LocalUses
{
    private readonly Dictionary<Instruction, LocalUse> _reads = [];
    private readonly Dictionary<Instruction, List<LocalUse>> _addressReads = [];
    private readonly Dictionary<Instruction, List<LocalUse>> _sets = [];
    private readonly Dictionary<Instruction, List<LocalUse>> _possibleSets = [];

    /// <summary>
    /// Examines code that starts with an empty stack.
    /// </summary>
    /// <param name="method">The method the code is or will be in.</param>
    /// <param name="instructions">The instructions.</param>
    /// <param name="handlers">The exception handlers.</param>
    /// <param name="variables">The locals, in order.</param>
    public LocalUses(MethodDefinition method, List<Instruction> instructions, List<ExceptionHandler> handlers, List<VariableDefinition> variables)
    {
        var numbers = new Dictionary<VariableDefinition, int>();
        for (var i = 0; i < variables.Count; i++)
        {
            numbers.TryAdd(variables[i], i);
        }

        var values = new StackValues(method, instructions, handlers);
        for (var i = 0; i < instructions.Count; i++)
        {
            var instruction = instructions[i];
            if (instruction.Operand is FieldReference field && ClosureClass(field.DeclaringType) is not null)
            {
                AddCaptured(instructions, values, i, field);
            }
            else if (instruction.Operand is MethodReference called && RunsOrHandsOut(instruction, called) && ClosureClass(called.DeclaringType) is { } closure)
            {
                foreach (var type in WithOuter(closure))
                {
                    Add(_addressReads, instruction, LocalUse.AllCapturedIn(type));
                }
            }
            else if (NumberOf(instruction, numbers) is { } local)
            {
                if (SnippetLocals.IsStore(instruction))
                {
                    Add(_sets, instruction, new LocalUse(local));
                }
                else if (!SnippetLocals.IsAddress(instruction))
                {
                    _reads[instruction] = new LocalUse(local);
                }
                else
                {
                    FollowAddress(instructions, values, i, values.Depth(i), new LocalUse(local));
                }
            }
        }
    }

    /// <summary>
    /// Everything that is read or set, each once.
    /// </summary>
    public IEnumerable<LocalUse> All => _reads.Values.Concat(_addressReads.Values.SelectMany(uses => uses)).Concat(_sets.Values.SelectMany(uses => uses)).Distinct();

    /// <summary>
    /// Whether a type is a class the compiler made, as those for captured locals are: C# cannot write its name.
    /// </summary>
    /// <returns>The class, without generic arguments, or null.</returns>
    public static TypeDefinition? ClosureClass(TypeReference type) =>
        type.GetElementType() is TypeDefinition { IsValueType: false, Name: ['<', ..] } definition ? definition : null;

    /// <summary>
    /// What an instruction sets or possibly sets.
    /// </summary>
    public IEnumerable<LocalUse> PossiblySetBy(Instruction instruction) => _sets.GetValueOrDefault(instruction, []).Concat(_possibleSets.GetValueOrDefault(instruction, []));

    /// <summary>
    /// Whether an instruction certainly sets a local or field.
    /// </summary>
    public bool Sets(Instruction instruction, LocalUse use) => _sets.TryGetValue(instruction, out var sets) && sets.Exists(set => set.Covers(use));

    /// <summary>
    /// Whether an instruction reads a local or field.
    /// </summary>
    public bool Reads(Instruction instruction, LocalUse use) =>
        (_reads.TryGetValue(instruction, out var read) && read.Covers(use)) || (_addressReads.TryGetValue(instruction, out var reads) && reads.Exists(address => address.Covers(use)));

    private static int? NumberOf(Instruction instruction, Dictionary<VariableDefinition, int> numbers) => instruction.Operand switch
    {
        VariableDefinition variable => numbers.TryGetValue(variable, out var number) ? number : null,

        // Not in a weaver yet, which puts the local in the place of its number.
        int number when instruction.OpCode.OperandType is OperandType.InlineVar or OperandType.ShortInlineVar => number,
        _ => SnippetLocals.IndexOf(instruction)
    };

    private static void Add(Dictionary<Instruction, List<LocalUse>> uses, Instruction instruction, LocalUse use)
    {
        if (!uses.TryGetValue(instruction, out var list))
        {
            uses.Add(instruction, list = []);
        }

        list.Add(use);
    }

    /// <summary>
    /// A constructor only makes the object, whose fields have no value yet.
    /// </summary>
    private static bool RunsOrHandsOut(Instruction instruction, MethodReference called) =>
        called.HasThis && called.Name != ".ctor" && instruction.OpCode.Code is Code.Call or Code.Callvirt or Code.Ldftn or Code.Ldvirtftn;

    /// <summary>
    /// A closure class and those whose objects its object refers to, for the locals of the scopes around it.
    /// </summary>
    private static HashSet<TypeDefinition> WithOuter(TypeDefinition closure)
    {
        var types = new HashSet<TypeDefinition>();
        var pending = new Stack<TypeDefinition>([closure]);
        while (pending.TryPop(out var type))
        {
            if (!types.Add(type))
            {
                continue;
            }

            foreach (var field in type.Fields)
            {
                if (ClosureClass(field.FieldType) is { } outer)
                {
                    pending.Push(outer);
                }
            }
        }

        return types;
    }

    private void AddCaptured(List<Instruction> instructions, StackValues values, int at, FieldReference field)
    {
        var instruction = instructions[at];
        var place = LocalUse.Captured(field);
        switch (instruction.OpCode.Code)
        {
            case Code.Stfld:
                Add(_sets, instruction, place);
                break;
            case Code.Ldfld or Code.Ldtoken:
                Add(_addressReads, instruction, place);
                break;
            case Code.Ldflda:
                // The address takes the place of the reference to the object.
                FollowAddress(instructions, values, at, values.Depth(at) - 1, place);
                break;
        }
    }

    /// <summary>
    /// Finds the instruction that takes an address from the stack, and records what it does with it.
    /// </summary>
    private void FollowAddress(List<Instruction> instructions, StackValues values, int at, int height, LocalUse place)
    {
        // The address of a field of a struct takes the place of that of the struct. Every step of the way has to be certain.
        var found = values.Find(at, height);
        var isCertain = found is { IsCertain: true };
        while (found is { User: var next } && instructions[next] is { OpCode.Code: Code.Ldflda, Operand: FieldReference field })
        {
            place = place.Of(field);
            found = values.Find(next, height);
            isCertain &= found is { IsCertain: true };
        }

        if (found is not { } use)
        {
            Add(_addressReads, instructions[at], place);
            Add(_possibleSets, instructions[at], place);

            return;
        }

        // Where a jump from elsewhere comes in, the address on the stack can be another one.
        AddAddress(instructions[use.User], place, use.Above, isCertain);
    }

    /// <summary>
    /// Records what an instruction does with the address of a local or field.
    /// </summary>
    /// <param name="user">The instruction.</param>
    /// <param name="place">The local or field.</param>
    /// <param name="above">How many values were on the stack above the address.</param>
    /// <param name="isCertain">Whether the instruction always gets this address.</param>
    private void AddAddress(Instruction user, LocalUse place, int above, bool isCertain)
    {
        var called = user.OpCode.Code is Code.Call or Code.Callvirt or Code.Newobj ? user.Operand as MethodReference : null;
        var isSetByCall = called is null ? false : IsSetByCall(called, user.OpCode.Code is Code.Newobj, above);
        LocalUse? set = user.OpCode.Code switch
        {
            Code.Initobj => place,
            Code.Stobj or (>= Code.Stind_Ref and <= Code.Stind_R8) or Code.Stind_I when above == 1 => place,
            Code.Stfld when above == 1 => place.Of((FieldReference)user.Operand),
            _ when isSetByCall is true => place,
            _ => null
        };
        if (set is { } target && isCertain)
        {
            Add(_sets, user, target);

            return;
        }

        if (user.OpCode.Code is Code.Ldfld)
        {
            Add(_addressReads, user, place.Of((FieldReference)user.Operand));

            return;
        }

        Add(_addressReads, user, set ?? place);

        // Every other use needs a local that has a value.
        if (set is not null || isSetByCall is null || user.OpCode.Code is Code.Dup)
        {
            Add(_possibleSets, user, set ?? place);
        }
    }

    /// <summary>
    /// Whether a call sets what an argument points to: an <c>out</c> parameter does, and so does the constructor of a struct with its object. Null when the
    /// method cannot be looked up.
    /// </summary>
    private static bool? IsSetByCall(MethodReference called, bool isNew, int above)
    {
        var number = called.Parameters.Count - 1 - above;
        if (number < 0)
        {
            return !isNew && called.Name == ".ctor";
        }

        try
        {
            // A call with a variable number of arguments has more of them than the method has parameters.
            return called.Resolve() is { } method ? method.Parameters.ElementAtOrDefault(number) is { IsOut: true, IsIn: false } : null;
        }
        catch (Exception ex) when (ex is AssemblyResolutionException or ResolutionException or BadImageFormatException)
        {
            return null;
        }
    }
}
