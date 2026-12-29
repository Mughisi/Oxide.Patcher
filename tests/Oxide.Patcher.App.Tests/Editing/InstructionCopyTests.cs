using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// The copy of a listed instruction that "Replace this instruction" puts in a hook, woven by the real applier in the place of the instruction.
/// </summary>
public sealed class InstructionCopyTests
{
    private const string _unreadable = "This instruction cannot be copied: its operand has no form an IL hook can hold.";

    private const string _source = """
        using System;
        using System.Collections.Generic;

        public class Box<T>
        {
            public static T Shared;
            public T Value;
            public int Count;
            public T Give() { return Value; }
            public void Keep(T value) { Value = value; Count = Count + 1; Shared = value; }
        }

        public struct Spot { public int X; }

        public class Holder
        {
            public class Inner { public int Depth; public static int Twice(int n) { return n * 2; } }

            public int Count;
            public string Label;
            public List<int> Numbers = new List<int>();
            public Dictionary<string, List<int>> Named = new Dictionary<string, List<int>>();

            public void Run() { }
            public void Tick(int n) { }
            public void Tick(string s) { }
            public void Take(int[] n) { }
            public void Take(string s) { }
            public static T Pick<T>(T value) { return value; }
            public static T Twin<T>(T a) { return a; }
            public static T Twin<T>(T a, T b) { return a; }

            public void Text()
            {
                Label = "a\"b\nc\\d\te\rf";
                Label = "\0" + "1";
                Label = "\012\u0001z";
                Label = "plain";
                Label = "";
            }

            public void Numbered()
            {
                Count = 100;
                Count = -100;
                Count = 1000000;
                long huge = 5000000000L;
                float single = 1.5f;
                float none = float.NaN;
                double real = -0.0;
                double small = 0.1;
                decimal money = 2m;
                Count = (int)money + (int)huge + (int)single + (int)none + (int)real + (int)small;
                long wide = (long)money;
            }

            public int Branchy(int a, string s)
            {
                int l = a;
                if (l > 3) { Count = l; } else { s = "hi"; }
                Count = a > 1 ? 2 : 3;
                for (var i = 0; i < a; i++) { Run(); }
                return l + s.Length;
            }

            public int Cases(int a)
            {
                var sum = 0;
                switch (a)
                {
                    case 0: sum = 10; break;
                    case 1: sum = 20; break;
                    case 2: sum = 30; break;
                    case 3: sum = 40; break;
                }
                return sum;
            }

            public void Guarded()
            {
                Count = 0;
                try { Count = 1; Count = 4; } catch (Exception) { Count = 2; Count = 5; }
                Count = 3;
                try { try { Run(); } finally { Count = 6; Count = 7; } } catch (InvalidOperationException e) { Label = e.Message; }
                Count = 8;
            }

            public void Calls(object o, int[] many)
            {
                Run();
                Tick(3);
                Tick("x");
                Take(many);
                Take("y");
                var picked = Pick<string>("q");
                var boxed = Pick<int>(4);
                var twin = Twin<string>("x", "y");
                var h = (Holder)o;
                var list = (List<int>)o;
                var made = new Holder();
                Numbers.Add(1);
                Numbers.Clear();
                var count = Numbers.Count;
                var first = Numbers[0];
                foreach (var number in Numbers) { Count += number; }
                foreach (var pair in Named) { Label = pair.Key; }
                Named["a"] = Numbers;
                Named.TryGetValue("a", out var found);
                var box = new Box<int>();
                box.Count = 2;
                box.Value = 3;
                Box<int>.Shared = 4;
                box.Keep(5);
                var given = box.Give();
                var inner = new Inner();
                inner.Depth = Inner.Twice(2);
                var grid = new int[2, 2];
                grid[0, 0] = 1;
                var cell = grid[1, 1];
                object boxing = 1;
                var back = (int)boxing;
                var spot = new Spot();
                var spots = new Spot[2];
                spots[0] = spot;
                var type = typeof(int[]);
                var plain = typeof(Holder);
                var generic = typeof(List<int>);
                var open = typeof(List<>);
                var initial = new int[] { 1, 2, 3, 4, 5, 6, 7, 8 };
                Action run = Run;
                run();
                int Local(int n) { return n + Count; }
                Count = Local(1);
            }

            public int Many(int a, int b, int c, int d, int e)
            {
                int l0 = a, l1 = b, l2 = c, l3 = d, l4 = e, l5 = a + b;
                e = l5;
                return l5 + l4 + e;
            }
        }
        """;

    private static readonly byte[] _assembly = CorpusCompiler.Compile(_source, "Harness");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ImmutableArray<ListedInstruction> Listed(string method, string type = "Holder") => MethodListing.Read(Load(method, type).Method);

    // The assembly as a game folder has it, beside the reference assemblies it names, so members and types resolve as they do there.
    private static (AssemblyLoader Loader, MethodDefinition Method) Load(string method, string type = "Holder")
    {
        var references = typeof(HookHarness).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "CorpusReferenceDirectory").Value!;
        var store = new InMemoryAssemblyStore();
        store.Write("Harness.dll", _assembly);
        store.Write("System.Runtime.dll", File.ReadAllBytes(Path.Combine(references, "System.Runtime.dll")));
        store.Write("System.Collections.dll", File.ReadAllBytes(Path.Combine(references, "System.Collections.dll")));
        var loader = new AssemblyLoader(store, new DiagnosticList());
        var assembly = loader.LoadOriginal("Harness.dll", null) ?? throw new InvalidOperationException("The harness assembly did not load.");

        return (loader, assembly.MainModule.GetType(type).Methods.Single(m => m.Name == method));
    }

    private static InstructionData Copy(ListedInstruction row)
    {
        Assert.True(InstructionCopy.TryCreate(row, out var copy, out var reason), $"{row.OpCode} {row.Operand}: {reason}");
        Assert.Null(reason);
        Assert.False(copy.ReferencesNewInstruction);

        return copy;
    }

    private static string Refused(ListedInstruction row)
    {
        Assert.False(InstructionCopy.TryCreate(row, out var copy, out var reason), $"{row.OpCode} {row.Operand}");
        Assert.Null(copy);
        Assert.NotNull(reason);

        return reason;
    }

    [Fact]
    public void An_instruction_without_an_operand_is_copied_in_the_opj_spelling()
    {
        var rows = Listed("Branchy");

        Assert.Equal(new InstructionData("ret", OpType.None, null, false), Copy(rows[^1]));
        Assert.Equal(new InstructionData("ldarg_0", OpType.None, null, false), Copy(rows.First(row => row.OpCode == "ldarg.0")));
    }

    [Fact]
    public void A_string_is_copied_without_its_quotes_and_with_its_escapes_only_when_it_has_any()
    {
        var strings = Listed("Text").Where(row => row.OpCode == "ldstr").Select(Copy).ToList();

        Assert.Equal(
            [
                new InstructionData("ldstr", OpType.VerbatimString, """a\"b\nc\\d\te\rf""", false),
                new InstructionData("ldstr", OpType.VerbatimString, @"\u00001", false),
                new InstructionData("ldstr", OpType.VerbatimString, @"\u000012\u0001z", false),
                new InstructionData("ldstr", OpType.String, "plain", false),
                new InstructionData("ldstr", OpType.String, "", false),
            ],
            strings);
    }

    [Fact]
    public void A_number_is_copied_as_its_own_kind()
    {
        var rows = Listed("Numbered");

        InstructionData First(string opCode) => Copy(rows.First(row => row.OpCode == opCode));

        Assert.Equal(new InstructionData("ldc_i4_s", OpType.SByte, "100", false), First("ldc.i4.s"));
        Assert.Equal(new InstructionData("ldc_i4", OpType.Int32, "1000000", false), First("ldc.i4"));
        Assert.Equal(new InstructionData("ldc_i8", OpType.Int64, "5000000000", false), First("ldc.i8"));
        Assert.Equal(new InstructionData("ldc_r4", OpType.Single, "1.5", false), First("ldc.r4"));
        Assert.Equal(OpType.Double, First("ldc.r8").OpType);
    }

    [Fact]
    public void A_local_and_a_parameter_are_copied_as_their_numbers()
    {
        var rows = Listed("Many");

        Assert.Equal(new InstructionData("ldarg_s", OpType.Parameter, 3L, false), Copy(rows.First(row => row.OpCode == "ldarg.s")));
        Assert.Equal(new InstructionData("stloc_s", OpType.Variable, 4L, false), Copy(rows.First(row => row.OpCode == "stloc.s")));
    }

    [Fact]
    public void A_field_a_method_and_a_type_are_copied_as_the_listing_spells_them()
    {
        var rows = Listed("Calls");

        Assert.Equal(new InstructionData("ldfld", OpType.Field, "Harness|Holder|Numbers", false), Copy(rows.First(row => row.OpCode == "ldfld" && row.Operand.EndsWith("|Numbers", StringComparison.Ordinal))));
        Assert.Equal(new InstructionData("call", OpType.Method, "Harness|Holder|Run", false), Copy(rows.First(row => row.OpCode == "call" && row.Operand.EndsWith("|Run", StringComparison.Ordinal))));
        Assert.Equal(new InstructionData("castclass", OpType.Type, "Harness|Holder", false), Copy(rows.First(row => row.OpCode == "castclass")));
    }

    [Fact]
    public void A_branch_is_copied_as_the_number_of_its_target()
    {
        var rows = Listed("Branchy");
        var branch = rows.First(row => row.Operand.StartsWith("->", StringComparison.Ordinal));

        var copy = Copy(branch);

        Assert.Equal(new InstructionData(branch.OpCode.Replace('.', '_'), OpType.Instruction, long.Parse(branch.Operand[3..], CultureInfo.InvariantCulture), false), copy);
    }

    [Fact]
    public void A_switch_and_the_other_display_only_operands_are_refused()
    {
        var calls = Listed("Calls");

        Assert.Equal(_unreadable, Refused(Listed("Cases").Single(row => row.OpCode == "switch")));
        Assert.Equal(_unreadable, Refused(calls.First(row => row.OpCode == "ldtoken" && row.Operand.EndsWith("[]", StringComparison.Ordinal))));
        Assert.Equal(_unreadable, Refused(calls.First(row => row.Operand.EndsWith("|Add", StringComparison.Ordinal))));
        Assert.Equal(_unreadable, Refused(calls.First(row => row.Operand.Contains("|Pick[", StringComparison.Ordinal))));
        Assert.Equal(_unreadable, Refused(calls.First(row => row.OpCode == "stfld" && row.Operand.EndsWith("Box`1|Count", StringComparison.Ordinal))));
    }

    [Fact]
    public void A_branch_to_the_instruction_itself_is_refused()
    {
        var rows = Listed("Branchy");
        var branch = rows.First(row => row.Operand.StartsWith("->", StringComparison.Ordinal));

        var reason = Refused(branch with { Operand = "-> " + branch.Index.ToString(CultureInfo.InvariantCulture) });

        Assert.Equal("This instruction cannot be copied: it branches to itself, and the hook removes it.", reason);
    }

    [Fact]
    public void The_last_instruction_a_block_edge_and_the_neighbour_of_a_jump_cannot_be_replaced()
    {
        var guarded = Listed("Guarded");
        var cases = Listed("Cases");
        var branchy = Listed("Branchy");

        Assert.Equal("The last instruction of a method cannot be removed.", InstructionCopy.WhyNotReplaceable(guarded, guarded.Length - 1));
        Assert.Equal(
            "A hook cannot remove this instruction: a try, catch or finally block starts here or has just ended.",
            InstructionCopy.WhyNotReplaceable(guarded, guarded.First(row => row.IsBlockEdge).Index));
        var cased = cases.Single(row => row.OpCode == "switch").Operand[3..].Split(", ").Select(text => int.Parse(text, CultureInfo.InvariantCulture)).First();
        Assert.Equal("This instruction cannot be replaced alone: a switch jumps to it, and would jump past the copy.", InstructionCopy.WhyNotReplaceable(cases, cased));
        var merge = branchy.First(row => row.OpCode.StartsWith("br", StringComparison.Ordinal) && row.OpCode is "br" or "br.s");
        var beforeMerge = int.Parse(merge.Operand[3..], CultureInfo.InvariantCulture) - 1;
        Assert.Equal("This instruction cannot be replaced alone: a jump to the next instruction would run the copy.", InstructionCopy.WhyNotReplaceable(branchy, beforeMerge));
        Assert.Null(InstructionCopy.WhyNotReplaceable(branchy, 0));
    }

    [Fact]
    public void An_instruction_the_next_one_jumps_back_to_cannot_be_replaced()
    {
        ImmutableArray<ListedInstruction> rows =
        [
            new(0, 0, "nop", "", true, null),
            new(1, 1, "br.s", "-> 0", false, null),
            new(2, 3, "ret", "", false, null),
        ];

        Assert.Equal("This instruction cannot be replaced alone: the next instruction jumps back to it, and would jump to itself.", InstructionCopy.WhyNotReplaceable(rows, 0));
    }

    [Fact]
    public void A_copy_in_place_of_every_instruction_of_a_method_gives_the_same_body()
    {
        var methods = new (string Type, string Method)[]
        {
            ("Holder", "Text"), ("Holder", "Numbered"), ("Holder", "Branchy"), ("Holder", "Cases"), ("Holder", "Guarded"), ("Holder", "Calls"), ("Holder", "Many"),
            ("Holder", ".ctor"), ("Box`1", "Keep"),
        };
        var replaced = 0;
        var refused = new List<string>();
        var different = new List<string>();

        foreach (var (type, name) in methods)
        {
            var rows = Listed(name, type);
            foreach (var row in rows)
            {
                if (!InstructionCopy.TryCreate(row, out var copy, out var reason))
                {
                    refused.Add($"{name} #{row.Index} {row.OpCode} {row.Operand}: {reason}");
                    continue;
                }

                if (InstructionCopy.WhyNotReplaceable(rows, row.Index) is not null)
                {
                    continue;
                }

                string before, after;
                HookResult result;
                try
                {
                    (result, before, after) = Replace(type, name, row.Index, copy);
                }
                catch (ArgumentException fault)
                {
                    different.Add($"{name} #{row.Index} {row.OpCode} {row.Operand}: {fault.Message}");
                    continue;
                }

                replaced++;

                if (result.Outcome != HookOutcome.Applied)
                {
                    different.Add($"{name} #{row.Index} {row.OpCode} {row.Operand}: {result.Reason}");
                }
                else if (after != before)
                {
                    var now = after.Split('\n');
                    var then = before.Split('\n');
                    var at = Enumerable.Range(0, Math.Min(now.Length, then.Length)).FirstOrDefault(i => now[i] != then[i]);
                    different.Add($"{name} #{row.Index} {row.OpCode} {row.Operand}: line {at} '{then[at]}' became '{now[at]}'");
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"Replaced {replaced}; cannot be copied:\n{string.Join('\n', refused)}");
        Assert.True(different.Count == 0, string.Join('\n', different));
        Assert.True(replaced > 200, $"Only {replaced} rows were woven.");
    }

    // The hook "Replace this instruction" makes, woven by the applier: the whole body before it, and after it as the patched assembly is written and read again.
    private static (HookResult Result, string Before, string After) Replace(string type, string name, int index, InstructionData copy)
    {
        var (loader, method) = Load(name, type);
        var weaver = new ILWeaver(method.Body, method.Module);
        var before = IlAssert.DumpFull(weaver.Instructions, weaver.Variables, weaver.ExceptionHandlers);
        var hook = HookHarness.Modify(index, [copy], removeCount: 1, typeName: type);
        var context = new HookApplyContext(method.Module.Assembly, method, weaver, null, loader, new Dictionary<HookId, HookDefinition>(), new DiagnosticList());
        var result = new ModifyHookApplier().Apply(hook, context);
        weaver.Apply(method.Body);
        using var written = new MemoryStream();
        method.Module.Assembly.Write(written);
        written.Position = 0;
        using var patched = AssemblyDefinition.ReadAssembly(written);

        return (result, before, IlAssert.DumpFull(patched.MainModule.GetType(type).Methods.Single(m => m.Name == name)));
    }

    [Fact]
    public void Real_data_a_copy_in_place_of_the_instructions_of_the_hooked_methods_gives_the_same_instructions()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        var project = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(managed) || string.IsNullOrEmpty(project), "OXIDE_TEST_RUST_MANAGED or OXIDE_TEST_RUST_OPJ is not set");

        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(new DiskAssemblyStore(managed), diagnostics);
        var (read, _) = LegacyOpjReader.Read(File.ReadAllBytes(project));
        Assert.NotNull(read);
        var merged = new LayerMerger().Merge(read);
        var indexes = new Dictionary<string, AssemblyIndex?>(StringComparer.Ordinal);
        var applier = new ModifyHookApplier();
        var methods = 0;
        var rowCount = 0;
        var woven = 0;
        var notCopied = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var notReplaced = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var different = new List<string>();

        foreach (var (assemblyName, typeName, signature) in merged.Manifests.SelectMany(m => m.Hooks).Select(h => (h.Hook.AssemblyName, h.Hook.TypeName, h.Hook.Signature)).Distinct())
        {
            if (!indexes.TryGetValue(assemblyName, out var index))
            {
                index = loader.LoadOriginal(assemblyName, null) is { } loaded ? new AssemblyIndex(loaded) : null;
                indexes[assemblyName] = index;
            }

            if (index?.FindMethod(typeName, signature) is not { HasBody: true } method)
            {
                continue;
            }

            Token.ThrowIfCancellationRequested();

            methods++;
            var assembly = method.Module.Assembly;
            var rows = MethodListing.Read(method);
            rowCount += rows.Length;
            var body = method.Body.Instructions;
            List<Instruction> own = [.. body];
            var positions = Positions(own);
            foreach (var row in rows)
            {
                if (!InstructionCopy.TryCreate(row, out var copy, out var reason))
                {
                    var kind = reason + " (" + row.OpCode + ")";
                    notCopied[kind] = notCopied.GetValueOrDefault(kind) + 1;
                    continue;
                }

                if (InstructionCopy.WhyNotReplaceable(rows, row.Index) is { } why)
                {
                    notReplaced[why] = notReplaced.GetValueOrDefault(why) + 1;
                    continue;
                }

                var hook = new ModifyHook(HookId.From(assemblyName, typeName, signature, "Copy"), "Copy", "Copy", null, null, assemblyName, typeName, signature, "hash", false, null, null, 0, null)
                {
                    InjectionIndex = row.Index,
                    IndexBase = IndexBase.Original,
                    RemoveCount = 1,
                    Instructions = [copy],
                };
                var weaver = new ILWeaver(method.Body, method.Module);
                var result = applier.Apply(hook, new HookApplyContext(assembly, method, weaver, null, loader, new Dictionary<HookId, HookDefinition>(), diagnostics));
                woven++;

                // The whole assembly is not written for every row: what stops that is an operand with a part that was not imported into it.
                if (result.Outcome == HookOutcome.Applied && weaver.Instructions.Count > row.Index && !IsImported(weaver.Instructions[row.Index].Operand, method.Module))
                {
                    different.Add($"{typeName}::{signature.Name} #{row.Index} {row.OpCode} {row.Operand}: cannot be written");
                }
                if (result.Outcome != HookOutcome.Applied)
                {
                    different.Add($"{typeName}::{signature.Name} #{row.Index} {row.OpCode} {row.Operand}: {result.Reason}");
                }
                else if (Difference(method.Body, own, positions, weaver) is { } difference)
                {
                    different.Add($"{typeName}::{signature.Name} #{row.Index} {row.OpCode} {row.Operand}: {difference}");
                }
            }
        }

        var report = $"{methods} hooked methods, {rowCount} instructions, {woven} replaced by their copy.\nCannot be copied: {notCopied.Values.Sum()}\n"
            + string.Join('\n', notCopied.Select(entry => $"  {entry.Value} {entry.Key}"))
            + $"\nCopied but not replaceable: {notReplaced.Values.Sum()}\n" + string.Join('\n', notReplaced.Select(entry => $"  {entry.Value} {entry.Key}"));
        TestContext.Current.TestOutputHelper?.WriteLine(report);

        Assert.True(different.Count == 0, $"{different.Count} of {woven} differ:\n{string.Join('\n', different.Take(40))}");
        Assert.True(woven > rowCount / 2);
    }

    private static bool IsImported(object? operand, ModuleDefinition module) => operand switch
    {
        GenericInstanceMethod method => method.Module == module && method.GenericArguments.All(argument => IsImported(argument, module)),
        MethodReference method => method.Module == module && IsImported(method.DeclaringType, module),
        GenericInstanceType type => IsImported(type.ElementType, module) && type.GenericArguments.All(argument => IsImported(argument, module)),
        TypeSpecification type => IsImported(type.ElementType, module),
        TypeReference type => type is GenericParameter || type.Module == module,
        MemberReference member => member.Module == module,
        _ => true,
    };

    private static Dictionary<Instruction, int> Positions(List<Instruction> instructions)
    {
        var positions = new Dictionary<Instruction, int>(instructions.Count);
        for (var i = 0; i < instructions.Count; i++)
        {
            positions[instructions[i]] = i;
        }

        return positions;
    }

    // What the woven method does otherwise than the method's own: the opcode, the operand (a member by its signature and the definition it names, a
    // jump by the number of its target), the exception handlers. Null when nothing differs. The weaver writes a short jump long when the removal stretched it
    // past its reach.
    private static string? Difference(Mono.Cecil.Cil.MethodBody original, List<Instruction> body, Dictionary<Instruction, int> positions, ILWeaver weaver)
    {
        if (weaver.Instructions.Count != body.Count)
        {
            return $"{weaver.Instructions.Count} instructions";
        }

        var woven = Positions(weaver.Instructions);
        for (var i = 0; i < body.Count; i++)
        {
            var (then, now) = (body[i], weaver.Instructions[i]);
            var same = (then.OpCode == now.OpCode || (then.Operand is Instruction && now.OpCode.Name + ".s" == then.OpCode.Name)) && then.Operand switch
            {
                Instruction target => now.Operand is Instruction other && woven.GetValueOrDefault(other, -1) == positions[target],
                Instruction[] table => now.Operand is Instruction[] other && other.Select(t => woven.GetValueOrDefault(t, -1)).SequenceEqual(table.Select(t => positions[t])),
                // A type another assembly forwards is named where it is: the same definition under another scope.
                MemberReference member => now.Operand is MemberReference other && Spelled(member) == Spelled(other) && member.Resolve() == other.Resolve(),
                var operand => Equals(operand, now.Operand),
            };
            if (!same)
            {
                return $"#{i} {then.OpCode.Name} {Spelled(then.Operand)} became {now.OpCode.Name} {Spelled(now.Operand)}";
            }
        }

        return Boundaries(original.ExceptionHandlers, positions).SequenceEqual(Boundaries(weaver.ExceptionHandlers, woven))
            ? null
            : "the exception handlers differ";
    }

    // Each handler by the numbers of the instructions its blocks start and end at: -1 where it names none (the block runs to the end of the method), -2 where
    // it names one that is not in the method any more.
    private static IEnumerable<(ExceptionHandlerType, string?, int, int, int, int, int)> Boundaries(IEnumerable<ExceptionHandler> handlers, Dictionary<Instruction, int> positions)
    {
        int At(Instruction? instruction) => instruction is null ? -1 : positions.GetValueOrDefault(instruction, -2);

        return handlers.Select(handler => (handler.HandlerType, handler.CatchType?.FullName, At(handler.TryStart), At(handler.TryEnd), At(handler.FilterStart), At(handler.HandlerStart), At(handler.HandlerEnd)));
    }

    private static string Spelled(object? operand) => operand switch
    {
        GenericInstanceMethod method => Spelled(method.ElementMethod) + "<" + string.Join(",", method.GenericArguments.Select(Shape)) + ">",
        MethodReference method => Shape(method.ReturnType) + " " + Spelled(method.DeclaringType) + "::" + method.Name + "(" + string.Join(",", method.Parameters.Select(p => Shape(p.ParameterType))) + ")",
        FieldReference field => Shape(field.FieldType) + " " + Spelled(field.DeclaringType) + "::" + field.Name,
        TypeReference type => Shape(type),
        _ => Convert.ToString(operand, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    // A type as a signature in the file holds it: a generic parameter by its position, whatever name the reference has for it.
    private static string Shape(TypeReference type) => type switch
    {
        GenericParameter parameter => (parameter.Type == GenericParameterType.Method ? "!!" : "!") + parameter.Position.ToString(CultureInfo.InvariantCulture),
        GenericInstanceType generic => generic.ElementType.FullName + "<" + string.Join(",", generic.GenericArguments.Select(Shape)) + ">",
        ArrayType array => Shape(array.ElementType) + "[" + array.Rank.ToString(CultureInfo.InvariantCulture) + "]",
        ByReferenceType byReference => Shape(byReference.ElementType) + "&",
        PointerType pointer => Shape(pointer.ElementType) + "*",
        IModifierType modified => Shape(modified.ElementType) + " modifier " + modified.ModifierType.FullName,
        _ => type.FullName,
    };
}
