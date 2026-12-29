using System.Collections.Immutable;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.Assemblies;

public sealed class MethodListingTests
{
    private const string _source = """
        public class Holder
        {
            public int Count;
            public string Label;
            public void Run() { }
            public void Tick(int n) { }
            public void Tick(string s) { }
            public static T Pick<T>(T value) { return value; }
            public static T Twin<T>(T a) { return a; }
            public static T Twin<T>(T a, T b) { return a; }

            public int Branchy(int a, string s)
            {
                int l = a;
                if (l > 3) { Count = l; } else { s = "hi"; }
                return l + s.Length;
            }

            public int Pick3(int a)
            {
                switch (a)
                {
                    case 0: return 10;
                    case 1: return 20;
                    case 2: return 30;
                }
                return 0;
            }

            public void Use(object o)
            {
                Count = 1000;
                Count = 100;
                Label = "a\"b\nc";
                Run();
                Tick(3);
                Tick("x");
                var picked = Pick<string>("q");
                var twin = Twin<string>("x", "y");
                var h = (Holder)o;
                var made = new Holder();
            }

            public int Many(int a, int b, int c, int d, int e)
            {
                int l0 = a, l1 = b, l2 = c, l3 = d, l4 = e, l5 = a + b;
                return l5 + l4;
            }

            public void Regions()
            {
                Count = 0;
                try { Count = 1; } catch (System.Exception) { Count = 2; }
                Count = 3;
            }

            public void Nested()
            {
                try
                {
                    try { Count = 11; } finally { Count = 12; }
                }
                catch (System.Exception) { Count = 13; }
            }

            public string Mix(int n, Holder other)
            {
                Holder tmp = other;
                int k = n;
                return tmp.ToString() + k;
            }
        }

        public abstract class Shape
        {
            public abstract int Area();
        }
        """;

    private static AssemblyDefinition Load() =>
        AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(_source, "Fmt")));

    private static MethodDefinition Method(AssemblyDefinition assembly, string type, string name) =>
        assembly.MainModule.GetType(type).Methods.Single(m => m.Name == name);

    [Fact]
    public void Lists_every_instruction_with_original_index_and_offset()
    {
        using var assembly = Load();
        var method = Method(assembly, "Holder", "Branchy");

        var listing = MethodListing.Read(method);

        Assert.Equal(method.Body.Instructions.Count, listing.Length);
        for (var i = 0; i < listing.Length; i++)
        {
            var instruction = method.Body.Instructions[i];
            Assert.Equal(i, listing[i].Index);
            Assert.Equal(instruction.Offset, listing[i].Offset);
            Assert.Equal(instruction.OpCode.Name, listing[i].OpCode);
        }

        Assert.Equal(0, listing[0].Offset);
        Assert.True(listing.Select(row => row.Offset).SequenceEqual(listing.Select(row => row.Offset).Order()));
    }

    [Fact]
    public void Marks_branch_targets()
    {
        using var assembly = Load();
        var method = Method(assembly, "Holder", "Branchy");
        var instructions = method.Body.Instructions;
        var targets = instructions.Select(i => i.Operand).OfType<Instruction>().Select(instructions.IndexOf).ToHashSet();

        var listing = MethodListing.Read(method);

        Assert.NotEmpty(targets);
        Assert.Equal(
            Enumerable.Range(0, instructions.Count).Where(targets.Contains),
            listing.Where(row => row.IsBranchTarget).Select(row => row.Index));
        Assert.False(listing[0].IsBranchTarget);
    }

    [Fact]
    public void Formats_branches_and_switches_as_indices()
    {
        using var assembly = Load();
        var method = Method(assembly, "Holder", "Pick3");
        var instructions = method.Body.Instructions;
        var branch = instructions.Single(i => i.OpCode.Code == Code.Switch);
        var expected = "-> " + string.Join(", ", ((Instruction[])branch.Operand).Select(instructions.IndexOf));

        var listing = MethodListing.Read(method);

        Assert.Equal(expected, listing[instructions.IndexOf(branch)].Operand);
        Assert.All(((Instruction[])branch.Operand).Select(instructions.IndexOf), index => Assert.True(listing[index].IsBranchTarget));

        var other = Method(assembly, "Holder", "Branchy");
        var jump = other.Body.Instructions.First(i => i.Operand is Instruction);
        Assert.Equal("-> " + other.Body.Instructions.IndexOf((Instruction)jump.Operand), MethodListing.Read(other)[other.Body.Instructions.IndexOf(jump)].Operand);
    }

    [Fact]
    public void Formats_operands_like_the_opj_does()
    {
        using var assembly = Load();
        var listing = MethodListing.Read(Method(assembly, "Holder", "Use"));

        string Operand(string opCode, string contains) =>
            listing.First(row => row.OpCode == opCode && row.Operand.Contains(contains, StringComparison.Ordinal)).Operand;

        Assert.Equal("Fmt|Holder|Count", Operand("stfld", "Count"));
        Assert.Equal("Fmt|Holder|Label", Operand("stfld", "Label"));
        Assert.Equal("Fmt|Holder|Run", Operand("call", "|Run"));
        Assert.Equal("Fmt|Holder|Tick(System.Runtime|System.Int32)", Operand("call", "Tick(System.Runtime|System.Int32)"));
        Assert.Equal("Fmt|Holder|Tick(System.Runtime|System.String)", Operand("call", "Tick(System.Runtime|System.String)"));
        Assert.Equal("Fmt|Holder|Pick[System.Runtime|System.String]", Operand("call", "Pick"));
        Assert.Equal("Fmt|Holder|Twin[System.Runtime|System.String](!!0, !!0)", Operand("call", "Twin"));
        Assert.Equal("Fmt|Holder|.ctor", Operand("newobj", ".ctor"));
        Assert.Equal("Fmt|Holder", listing.Single(row => row.OpCode == "castclass").Operand);
        Assert.Equal("\"a\\\"b\\nc\"", listing.Single(row => row.OpCode == "ldstr" && row.Operand.StartsWith("\"a", StringComparison.Ordinal)).Operand);
        Assert.Equal("\"q\"", listing.Single(row => row.OpCode == "ldstr" && row.Operand == "\"q\"").Operand);
        Assert.Equal("1000", listing.Single(row => row.OpCode == "ldc.i4").Operand);
        Assert.Equal("100", listing.Single(row => row.OpCode == "ldc.i4.s").Operand);
        Assert.All(listing.Where(row => row.OpCode is "ldarg.0" or "nop" or "ret"), row => Assert.Equal(string.Empty, row.Operand));
    }

    [Fact]
    public void Formats_locals_and_parameters_as_the_bare_index_a_Modify_instruction_takes()
    {
        using var assembly = Load();
        var listing = MethodListing.Read(Method(assembly, "Holder", "Many"));

        // The IL slots of an instance method start at 1 (0 is this); the operand of a Modify instruction counts parameters from 0.
        Assert.Equal(["3", "4"], listing.Where(row => row.OpCode == "ldarg.s").Select(row => row.Operand));
        Assert.Contains(listing, row => row.OpCode == "stloc.s" && row.Operand == "5");
        Assert.Contains(listing, row => row.OpCode == "ldloc.s" && row.Operand == "4");
        var shortForms = MethodListing.Read(Method(assembly, "Holder", "Mix")).Where(row => row.OpCode.StartsWith("ldloc.", StringComparison.Ordinal) && char.IsDigit(row.OpCode[^1])).ToList();
        Assert.NotEmpty(shortForms);
        Assert.All(shortForms, row => Assert.Equal(string.Empty, row.Operand));
    }

    [Fact]
    public void Local_and_parameter_operand_text_is_accepted_by_the_Modify_hook_applier()
    {
        const string source = """
            public class T
            {
                public int M(int a, int b, int c, int d, int e)
                {
                    int l0 = a, l1 = b, l2 = c, l3 = d, l4 = e, l5 = a + b;
                    return l5 + l4;
                }
            }
            """;
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(source, "Rt")));
        var listed = MethodListing.Read(assembly.MainModule.GetType("T").Methods.Single(m => m.Name == "M"))
            .Where(row => row.OpCode is "ldarg.s" or "ldloc.s" or "stloc.s")
            .ToList();
        Assert.Contains(listed, row => row.OpCode == "ldarg.s");
        Assert.Contains(listed, row => row.OpCode == "ldloc.s");

        // Every listed operand is typed into a hook instruction as text, as a person would, followed by a pop (or a load for the store).
        var instructions = new List<InstructionData>();
        foreach (var row in listed)
        {
            var opType = row.OpCode == "ldarg.s" ? OpType.Parameter : OpType.Variable;
            instructions.Add(new InstructionData(row.OpCode.Replace('.', '_'), opType, row.Operand, false));
            if (row.OpCode == "stloc.s")
            {
                continue;
            }

            instructions.Add(new InstructionData("pop", OpType.None, null, false));
        }

        // A store needs a value on the stack: load a constant first.
        var withValues = new List<InstructionData>();
        foreach (var instruction in instructions)
        {
            if (instruction.OpCode == "stloc_s")
            {
                withValues.Add(new InstructionData("ldc_i4_0", OpType.None, null, false));
            }

            withValues.Add(instruction);
        }

        var run = HookHarness.Run(source, "T", "M", [HookHarness.Modify(0, withValues, typeName: "T")]);

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        var woven = run.Method.Body.Instructions.Take(withValues.Count).ToList();
        foreach (var row in listed)
        {
            var inserted = woven.Single(i => i.OpCode.Name == row.OpCode && (i.Operand is ParameterDefinition p ? p.Index : ((VariableDefinition)i.Operand).Index).ToString(System.Globalization.CultureInfo.InvariantCulture) == row.Operand);
            Assert.NotNull(inserted);
        }
    }

    [Fact]
    public void Marks_instructions_inside_try_and_handler_regions()
    {
        using var assembly = Load();
        var method = Method(assembly, "Holder", "Regions");
        var listing = MethodListing.Read(method);

        int? RegionOfStore(int value)
        {
            var instruction = method.Body.Instructions.Single(i => i.OpCode.Code == Code.Stfld && i.Previous.OpCode.Code == Code.Ldc_I4_0 + value);

            return listing[method.Body.Instructions.IndexOf(instruction)].ProtectedRegion;
        }

        Assert.Null(RegionOfStore(0));
        Assert.Equal(1, RegionOfStore(1));
        Assert.Equal(1, RegionOfStore(2));
        Assert.Null(RegionOfStore(3));
        Assert.Null(listing[^1].ProtectedRegion);
    }

    [Fact]
    public void Numbers_nested_regions_by_clause_and_takes_the_innermost()
    {
        using var assembly = Load();
        var method = Method(assembly, "Holder", "Nested");
        var listing = MethodListing.Read(method);
        Assert.Equal(2, method.Body.ExceptionHandlers.Count);
        Assert.Equal(ExceptionHandlerType.Finally, method.Body.ExceptionHandlers[0].HandlerType);

        int? RegionOfStore(int value)
        {
            var instruction = method.Body.Instructions.Single(i => i.OpCode.Code == Code.Stfld && i.Previous.OpCode.Code == Code.Ldc_I4_S && Equals(i.Previous.Operand, (sbyte)value));

            return listing[method.Body.Instructions.IndexOf(instruction)].ProtectedRegion;
        }

        Assert.Equal(1, RegionOfStore(11));
        Assert.Equal(1, RegionOfStore(12));
        Assert.Equal(2, RegionOfStore(13));
    }

    private const string _operands = """
        using System.Collections.Generic;

        public class Box<T>
        {
            public T Value;
            public int Count;
            public void Keep(T value) { Value = value; Count = 1; }
        }

        public class Uses
        {
            public static T Pick<T>(T value) { return value; }
            public void Generics()
            {
                Pick<int>(1);
                Pick<Uses>(this);
                new Box<string>().Keep(null);
            }

            public void Spell(object o, int[] many)
            {
                var list = new List<int>();
                list.Add(1);
                list.Clear();
                var box = new Box<int>();
                box.Count = 2;
                var type = typeof(int[]);
                var plain = typeof(Uses);
                var cast = (string)o;
                switch (many.Length) { case 0: Spell(o, many); break; case 1: break; case 2: Spell(null, many); break; case 3: break; }
            }

            public void Number()
            {
                var small = 100;
                var large = 1000000;
                var huge = 5000000000L;
                var single = 1.5f;
                var real = 2.5;
                var text = "plain";
            }
        }
        """;

    private static ImmutableArray<ListedInstruction> ListOperands(string type, string method)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(_operands, "Kinds")));

        return MethodListing.Read(Method(assembly, type, method));
    }

    [Fact]
    public void Says_what_kind_of_operand_a_Modify_instruction_gives_each_row()
    {
        var spell = ListOperands("Uses", "Spell");
        var number = ListOperands("Uses", "Number");

        OpType? Kind(ImmutableArray<ListedInstruction> rows, string opCode) => rows.First(row => row.OpCode == opCode).OperandKind;

        Assert.Equal(OpType.SByte, Kind(number, "ldc.i4.s"));
        Assert.Equal(OpType.Int32, Kind(number, "ldc.i4"));
        Assert.Equal(OpType.Int64, Kind(number, "ldc.i8"));
        Assert.Equal(OpType.Single, Kind(number, "ldc.r4"));
        Assert.Equal(OpType.Double, Kind(number, "ldc.r8"));
        Assert.Equal(OpType.String, Kind(number, "ldstr"));
        Assert.Equal(OpType.None, Kind(number, "ret"));
        Assert.Equal(OpType.Instruction, spell.First(row => row.Operand.StartsWith("->", StringComparison.Ordinal) && row.OpCode != "switch").OperandKind);
        Assert.Equal(OpType.Type, Kind(spell, "castclass"));
        Assert.Equal(OpType.Type, spell.Single(row => row.OpCode == "ldtoken" && row.Operand == "Kinds|Uses").OperandKind);
        Assert.Equal(OpType.Method, spell.First(row => row.Operand.EndsWith("|Clear", StringComparison.Ordinal)).OperandKind);
        Assert.Equal(OpType.Field, ListOperands("Box`1", "Keep").First(row => row.Operand.EndsWith("|Count", StringComparison.Ordinal)).OperandKind);
    }

    [Fact]
    public void An_operand_no_Modify_instruction_can_hold_has_no_kind()
    {
        var spell = ListOperands("Uses", "Spell");

        // A switch table; a field of a generic type instance; an array type; a method whose parameter is a generic parameter of its generic type.
        Assert.Null(spell.Single(row => row.OpCode == "switch").OperandKind);
        Assert.Null(spell.Single(row => row.OpCode == "stfld" && row.Operand.EndsWith("|Count", StringComparison.Ordinal)).OperandKind);
        Assert.Null(spell.Single(row => row.OpCode == "ldtoken" && row.Operand.EndsWith("[]", StringComparison.Ordinal)).OperandKind);
        Assert.Null(spell.Single(row => row.Operand.EndsWith("|Add", StringComparison.Ordinal)).OperandKind);
    }

    // The applier leaves the type arguments of a generic type or method of the patched assembly as it found them, and one of another assembly cannot be written.
    [Fact]
    public void A_generic_of_the_assembly_itself_over_a_type_of_another_has_no_kind()
    {
        var rows = ListOperands("Uses", "Generics");

        Assert.Null(rows.Single(row => row.Operand.Contains("Pick[System.Runtime|System.Int32]", StringComparison.Ordinal)).OperandKind);
        Assert.Equal(OpType.Method, rows.Single(row => row.Operand.Contains("Pick[Kinds|Uses]", StringComparison.Ordinal)).OperandKind);
        Assert.Null(rows.Single(row => row.OpCode == "newobj").OperandKind);
    }

    private sealed class KnownAssemblies : DefaultAssemblyResolver
    {
        public void Add(AssemblyDefinition assembly) => RegisterAssembly(assembly);
    }

    // The applier takes the first field of the name in the type, whichever field the row has. IL allows two of one name.
    [Fact]
    public void A_field_whose_name_an_earlier_field_of_the_type_has_has_no_kind()
    {
        const string source = "public class Holder { public int Count; public string Other; public void Run() { Count = 1; Other = null; } }";
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(source, "Twins")));
        var method = Method(assembly, "Holder", "Run");
        method.DeclaringType.Fields.Single(field => field.Name == "Other").Name = "Count";

        var stores = MethodListing.Read(method).Where(row => row.OpCode == "stfld").ToArray();

        Assert.Equal([OpType.Field, null], stores.Select(row => row.OperandKind));
    }

    // The applier reads a field of the hooked type's name from the patched assembly, whatever assembly the operand names.
    [Fact]
    public void A_field_of_another_assemblys_type_with_the_hooked_types_name_has_no_kind()
    {
        const string source = "public class Holder { public static int Shared; public void Run() { } }";
        using var resolver = new KnownAssemblies();
        using var other = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(source, "Elsewhere")));
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(source, "Hooked")), new ReaderParameters { AssemblyResolver = resolver });
        resolver.Add(other);
        var method = Method(assembly, "Holder", "Run");
        var shared = method.Module.ImportReference(other.MainModule.GetType("Holder").Fields.Single());
        method.Body.Instructions.Insert(0, Instruction.Create(OpCodes.Ldsfld, shared));

        Assert.Null(MethodListing.Read(method).Single(row => row.OpCode == "ldsfld").OperandKind);
    }

    [Fact]
    public void Marks_the_instructions_where_a_try_or_handler_block_starts_or_has_just_ended()
    {
        using var assembly = Load();
        var method = Method(assembly, "Holder", "Regions");
        var handler = method.Body.ExceptionHandlers.Single();
        var edges = new[] { handler.TryStart, handler.TryEnd, handler.HandlerStart, handler.HandlerEnd }
            .Select(method.Body.Instructions.IndexOf)
            .Distinct()
            .Order()
            .ToArray();

        Assert.Equal(edges, MethodListing.Read(method).Where(row => row.IsBlockEdge).Select(row => row.Index));
    }

    [Fact]
    public void Symbols_marks_an_out_parameter()
    {
        const string source = "public class Holder { public void Split(int n, ref int left, out int right) { right = n; } }";
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(source, "Out")));

        var symbols = MethodListing.Symbols(Method(assembly, "Holder", "Split"));

        Assert.Equal([false, false, false, true], symbols.Take(4).Select(static symbol => symbol.IsOut));
    }

    [Fact]
    public void Symbols_lists_this_the_parameters_with_their_names_and_the_locals()
    {
        using var assembly = Load();
        var method = Method(assembly, "Holder", "Mix");

        var symbols = MethodListing.Symbols(method);

        Assert.Equal(
            [
                new ScopeSymbol(ScopeKind.This, "this", "this", "Holder"),
                new ScopeSymbol(ScopeKind.Parameter, "a0", "n", "int"),
                new ScopeSymbol(ScopeKind.Parameter, "a1", "other", "Holder"),
                new ScopeSymbol(ScopeKind.Local, "l0", null, "Holder"),
                new ScopeSymbol(ScopeKind.Local, "l1", null, "int"),
            ],
            symbols.Take(5));
        Assert.Equal(3 + method.Body.Variables.Count, symbols.Length);
        Assert.Equal("l2", symbols[5].Token);

        var staticSymbols = MethodListing.Symbols(Method(assembly, "Holder", "Pick"));
        Assert.Equal(new ScopeSymbol(ScopeKind.Parameter, "a0", "value", "T"), staticSymbols[0]);
        Assert.DoesNotContain(staticSymbols, static symbol => symbol.Kind == ScopeKind.This);
    }

    [Fact]
    public void A_method_without_a_body_lists_nothing()
    {
        using var assembly = Load();
        var method = Method(assembly, "Shape", "Area");

        Assert.False(method.HasBody);
        Assert.Empty(MethodListing.Read(method));
        Assert.Empty(MethodListing.Symbols(method));
    }

    [Fact]
    public void A_null_method_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() => MethodListing.Read(null!));
        Assert.Throws<ArgumentNullException>(() => MethodListing.Symbols(null!));
    }

    [Fact]
    public void Every_method_of_BasePlayer_lists_without_failing()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        Assert.SkipWhen(string.IsNullOrEmpty(managed), "OXIDE_TEST_RUST_MANAGED is not set");
        var loader = new AssemblyLoader(new DiskAssemblyStore(managed), new DiagnosticList());
        var assembly = loader.LoadOriginal("Assembly-CSharp.dll", null) ?? throw new InvalidOperationException("Assembly-CSharp did not load.");
        var methods = new AssemblyIndex(assembly).FindType("BasePlayer")!.Methods.Where(m => m.HasBody).ToList();

        foreach (var method in methods)
        {
            var listing = MethodListing.Read(method);
            Assert.Equal(method.Body.Instructions.Count, listing.Length);
            Assert.Equal(method.Parameters.Count + method.Body.Variables.Count + (method.HasThis ? 1 : 0), MethodListing.Symbols(method).Length);
        }

        Assert.True(methods.Count > 100);
    }

    [Fact]
    public void WireTool_AttemptClearSlot_lists_what_Cecil_shows()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        Assert.SkipWhen(string.IsNullOrEmpty(managed), "OXIDE_TEST_RUST_MANAGED is not set");
        var loader = new AssemblyLoader(new DiskAssemblyStore(managed), new DiagnosticList());
        var assembly = loader.LoadOriginal("Assembly-CSharp.dll", null) ?? throw new InvalidOperationException("Assembly-CSharp did not load.");
        var method = new AssemblyIndex(assembly).FindType("WireTool")!.Methods.Single(m => m.Name == "AttemptClearSlot");

        var listing = MethodListing.Read(method);

        Assert.Equal(method.Body.Instructions.Count, listing.Length);
        Assert.True(listing.Length > 3);
        Assert.Equal(["ldarg.0", "ldnull", "call"], listing.Take(3).Select(row => row.OpCode));
        Assert.StartsWith("UnityEngine.CoreModule|UnityEngine.Object|op_Inequality", listing[2].Operand, StringComparison.Ordinal);
        Assert.All(listing, row => Assert.Equal(method.Body.Instructions[row.Index].Offset, row.Offset));
    }
}
