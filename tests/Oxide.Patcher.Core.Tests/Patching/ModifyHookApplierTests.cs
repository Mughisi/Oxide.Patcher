using System.Globalization;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The Modify hook applier against hand-derived expectations of the legacy algorithm (<c>legacy/src/OpjData/Hooks/Modify.cs</c>). Method IL
/// is the Roslyn Debug build of <see cref="_source"/>; operands are written the way .opj files write them (<c>assembly|type|member</c>).
/// </summary>
public sealed partial class ModifyHookApplierTests
{
    private const string _source = """
        public class Other
        {
            public int F;
            public static int S;
            public static void Hit(int x) { }
            public static string Cat(string a, string b) { return a + b; }
            public static T Id<T>(T t) { return t; }
            public void Inst() { }
        }
        public class Gen<T> { public T Value; public void Put(T t) { Value = t; } public void Own(T t) { Value = t; } public T Get() { return Value; } }
        public class Outer { public class Inner { public int Z; } }
        public class C
        {
            public int Field;
            public void Iv() { }
            public int I(int x) { return x; }
            public void Two(int a, string b) { }
            public void Seq() { Field = 1; Field = 2; }
            public void Cl() { Other.Cat("a", "b"); }
            public void WithLocal() { int a = 1; string b = "q"; Field = a; }
            public int Branch(int x) { if (x == 0) { return 1; } return 2; }
            public int Sw(int x) { switch (x) { case 0: return 10; case 1: return 20; case 2: return 30; default: return 0; } }
        }
        """;

    private static InstructionData Ins(string opCode, OpType opType = OpType.None, object? operand = null, bool referencesNew = false) =>
        new(opCode, opType, operand, referencesNew);

    private static string[] Lines(MethodDefinition method) =>
        IlAssert.Dump(method).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static HookHarnessRun Run(string method, ModifyHook hook, string typeName = "C", bool oxideCoreInFolder = true) =>
        HookHarness.Run(_source, typeName, method, [hook], oxideCoreInFolder: oxideCoreInFolder);

    private static (MethodDefinition Method, HookResult Result) Apply(string method, ModifyHook hook) =>
        HookHarness.Apply(_source, hook.TypeName, method, hook);

    private static string[] Original(string method, string typeName = "C")
    {
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(_source, "Original")));

        return Lines(assembly.MainModule.GetType(typeName).Methods.Single(m => m.Name == method));
    }

    private static Instruction Inserted(MethodDefinition method, int index) => method.Body.Instructions[index];

    // ---- remove and insert ----

    [GeneratedRegex(@"^brfalse(\.s)? \d+$")]
    private static partial Regex ConditionalBranch();

    [Fact]
    public void Modify_removes_RemoveCount_instructions_at_the_index_and_inserts_the_listed_ones()
    {
        var original = Original("Seq");
        var (method, result) = Apply("Seq", HookHarness.Modify(5, [Ins("ldc_i4_7"), Ins("pop")], removeCount: 2));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal([.. original.Take(5), "ldc.i4.7", "pop", .. original.Skip(7)], Lines(method));
    }

    [Fact]
    public void A_removal_that_grows_to_a_whole_try_block_fails_the_hook_instead_of_renumbering_its_jumps()
    {
        // RemoveCount 1 at the start of a try block: the weaver removes the whole try block, so the k-th removed instruction is no longer the k-th
        // of the hook's range and a jump into the block could be pointed into the middle of the inserted code. The hook fails and changes nothing.
        const string source = "public class T { public static int A; public static void M() { try { A = 1; } finally { A = 2; } A = 3; } }";
        using var original = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(source, "Original")));
        var body = original.MainModule.GetType("T").Methods.Single(m => m.Name == "M").Body;
        var tryStart = body.Instructions.IndexOf(Assert.Single(body.ExceptionHandlers).TryStart);
        var before = Lines(original.MainModule.GetType("T").Methods.Single(m => m.Name == "M"));

        var run = HookHarness.Run(source, "T", "M", [HookHarness.Modify(tryStart, [Ins("nop"), Ins("nop"), Ins("nop")], removeCount: 1, typeName: "T")]);

        Assert.Equal(HookOutcome.Failed, Assert.Single(run.Results).Outcome);
        var error = Assert.Single(run.Diagnostics, static d => d.Severity == Severity.Error);
        Assert.Equal(DiagnosticCodes.InvalidRemoveCount, error.Code);
        Assert.Contains("try block", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, Lines(run.Method));
    }

    [Fact]
    public void Modify_with_no_instructions_only_removes()
    {
        var original = Original("Seq");
        var (method, result) = Apply("Seq", HookHarness.Modify(1, [], removeCount: 2));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal([.. original.Take(1), .. original.Skip(3)], Lines(method));
    }

    [Fact]
    public void Modify_with_nothing_to_remove_and_nothing_to_insert_changes_nothing()
    {
        var original = Original("Iv");
        var (method, result) = Apply("Iv", HookHarness.Modify(0, []));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal(original, Lines(method));
    }

    [Fact]
    public void Modify_inserts_in_front_of_the_instruction_at_the_index()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(1, [Ins("ldnull"), Ins("pop")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(method, "nop", "ldnull", "pop", "ret");
    }

    [Fact]
    public void IndexBase_Original_counts_the_vanilla_instructions_after_an_earlier_hook_added_some()
    {
        var run = HookHarness.Run(
            _source,
            "C",
            "Iv",
            [HookHarness.Simple(), HookHarness.Modify(1, [Ins("ldnull"), Ins("pop")], indexBase: IndexBase.Original)]);

        Assert.All(run.Results, r => Assert.Equal(HookOutcome.Applied, r.Outcome));
        // The Simple hook put four instructions in front of the nop; the vanilla ret is still the second original instruction.
        IlAssert.MethodIs(run.Method, "ldstr \"OnTest\"", "call System.Object Oxide.Core.Interface::CallHook(System.String)", "pop", "nop", "ldnull", "pop", "ret");
    }

    [Fact]
    public void IndexBase_Modified_counts_the_instructions_the_weaver_holds()
    {
        var run = HookHarness.Run(
            _source,
            "C",
            "Iv",
            [HookHarness.Simple(), HookHarness.Modify(1, [Ins("ldnull"), Ins("pop")])]);

        Assert.All(run.Results, r => Assert.Equal(HookOutcome.Applied, r.Outcome));
        IlAssert.MethodIs(run.Method, "ldstr \"OnTest\"", "ldnull", "pop", "call System.Object Oxide.Core.Interface::CallHook(System.String)", "pop", "nop", "ret");
    }

    [Fact]
    public void An_index_outside_the_body_fails_and_leaves_the_weaver_untouched()
    {
        var run = Run("Iv", HookHarness.Modify(2, [Ins("nop")]));

        var failure = Assert.Single(run.Results);
        Assert.Equal(HookOutcome.Failed, failure.Outcome);
        Assert.Equal(2, run.Weaver.Instructions.Count);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.InvalidRemoveCount || d.Code == DiagnosticCodes.InjectionIndexOutOfRange);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(-1)]
    public void A_remove_count_that_reaches_the_last_instruction_or_is_negative_fails_with_nothing_removed(int removeCount)
    {
        var run = Run("Iv", HookHarness.Modify(0, [Ins("nop")], removeCount: removeCount));

        var failure = Assert.Single(run.Results);
        Assert.Equal(HookOutcome.Failed, failure.Outcome);
        Assert.Equal(2, run.Weaver.Instructions.Count);
        var diagnostic = Assert.Single(run.Diagnostics, d => d.Severity == Severity.Error);
        Assert.Equal(DiagnosticCodes.InvalidRemoveCount, diagnostic.Code);
    }

    // ---- one test per operand kind ----

    [Fact]
    public void OpType_None_takes_no_operand()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("ldarg_0", OpType.None, "ignored")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal("ldarg.0", Lines(method)[0]);
    }

    [Fact]
    public void OpType_Byte_makes_a_byte_operand()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("unaligned", OpType.Byte, "1")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal((byte)1, Inserted(method, 0).Operand);
    }

    [Fact]
    public void OpType_SByte_makes_a_signed_byte_operand_from_a_string()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("ldc_i4_s", OpType.SByte, "-5")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal((sbyte)-5, Inserted(method, 0).Operand);
    }

    [Fact]
    public void OpType_Int32_makes_an_int_operand_from_a_number()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("ldc_i4", OpType.Int32, 1000L)]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal(1000, Inserted(method, 0).Operand);
        Assert.Equal("ldc.i4 1000", Lines(method)[0]);
    }

    [Fact]
    public void OpType_Int64_makes_a_long_operand()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("ldc_i8", OpType.Int64, 5000000000L)]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal(5000000000L, Inserted(method, 0).Operand);
    }

    [Fact]
    public void OpType_Single_parses_a_string_operand_with_the_invariant_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("ldc_r4", OpType.Single, "1.5")]));

            Assert.Equal(HookOutcome.Applied, result.Outcome);
            Assert.Equal(1.5f, Inserted(method, 0).Operand);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void OpType_Double_makes_a_double_operand()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("ldc_r8", OpType.Double, "2.25")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal(2.25, Inserted(method, 0).Operand);
    }

    [Fact]
    public void OpType_String_makes_a_string_operand()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("ldstr", OpType.String, "a\\nb")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal("a\\nb", Inserted(method, 0).Operand);
    }

    [Fact]
    public void OpType_VerbatimString_unescapes_the_operand()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("ldstr", OpType.VerbatimString, "a\\nb\\t\\u0041")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal("a\nb\tA", Inserted(method, 0).Operand);
    }

    [Fact]
    public void OpType_VerbatimString_with_a_bad_escape_fails()
    {
        var (_, result) = Apply("Iv", HookHarness.Modify(0, [Ins("ldstr", OpType.VerbatimString, "\\q")]));

        Assert.Equal(HookOutcome.Failed, result.Outcome);
    }

    [Fact]
    public void OpType_Instruction_points_at_the_instruction_of_the_method_with_that_index()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("br_s", OpType.Instruction, 1L)]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        // The method held nop (0) and ret (1); the branch now sits in front of the nop and still points at the ret.
        Assert.Same(method.Body.Instructions[2], Inserted(method, 0).Operand);
        Assert.Equal(Code.Ret, method.Body.Instructions[2].OpCode.Code);
    }

    [Fact]
    public void ReferencesNewInstruction_points_a_branch_at_the_inserted_instruction()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("br_s", OpType.Instruction, 2L, referencesNew: true), Ins("ldnull"), Ins("pop")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(method, "br.s 2", "ldnull", "pop", "nop", "ret");
        Assert.Same(method.Body.Instructions[2], Inserted(method, 0).Operand);
    }

    [Fact]
    public void ReferencesNewInstruction_can_point_forward_and_backward_within_the_inserted_instructions()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("nop"), Ins("br_s", OpType.Instruction, 0L, referencesNew: true)]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Same(method.Body.Instructions[0], Inserted(method, 1).Operand);
    }

    [Fact]
    public void ReferencesNewInstruction_with_an_index_past_the_inserted_instructions_fails()
    {
        var run = Run("Iv", HookHarness.Modify(0, [Ins("br_s", OpType.Instruction, 5L, referencesNew: true)]));

        Assert.Equal(HookOutcome.Failed, Assert.Single(run.Results).Outcome);
        Assert.Equal(2, run.Weaver.Instructions.Count);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.OperandTargetUnreachable);
    }

    [Fact]
    public void OpType_Instruction_with_an_index_outside_the_method_fails_without_touching_the_weaver()
    {
        var run = Run("Iv", HookHarness.Modify(0, [Ins("ldnull"), Ins("br_s", OpType.Instruction, 9L)]));

        Assert.Equal(HookOutcome.Failed, Assert.Single(run.Results).Outcome);
        Assert.Equal(2, run.Weaver.Instructions.Count);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.OperandTargetUnreachable);
    }

    [Fact]
    public void OpType_Instruction_pointing_at_an_instruction_the_hook_removes_fails()
    {
        var run = Run("Seq", HookHarness.Modify(5, [Ins("br_s", OpType.Instruction, 6L)], removeCount: 2));

        Assert.Equal(HookOutcome.Failed, Assert.Single(run.Results).Outcome);
        Assert.Equal(8, run.Weaver.Instructions.Count);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.OperandTargetUnreachable);
    }

    [Theory]
    [InlineData(OpType.Variable)]
    [InlineData(OpType.VariableIndex)]
    public void OpType_Variable_and_VariableIndex_use_the_local_with_that_index(OpType opType)
    {
        var run = Run("WithLocal", HookHarness.Modify(0, [Ins("ldloc_s", opType, 1L)]));

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        var operand = Assert.IsType<VariableDefinition>(Inserted(run.Method, 0).Operand);
        Assert.Same(run.Method.Body.Variables[1], operand);
    }

    [Fact]
    public void OpType_Variable_with_an_index_past_the_locals_fails()
    {
        var run = Run("WithLocal", HookHarness.Modify(0, [Ins("ldloc_s", OpType.Variable, 7L)]));

        Assert.Equal(HookOutcome.Failed, Assert.Single(run.Results).Outcome);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.OperandTargetUnreachable);
    }

    [Fact]
    public void OpType_Parameter_uses_the_parameter_with_that_index()
    {
        var run = Run("Two", HookHarness.Modify(0, [Ins("ldarg_s", OpType.Parameter, 1L)]));

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        Assert.Same(run.Method.Parameters[1], Inserted(run.Method, 0).Operand);
    }

    [Fact]
    public void OpType_Parameter_with_an_index_past_the_parameters_fails()
    {
        var run = Run("Two", HookHarness.Modify(0, [Ins("ldarg_s", OpType.Parameter, 2L)]));

        Assert.Equal(HookOutcome.Failed, Assert.Single(run.Results).Outcome);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.OperandTargetUnreachable);
    }

    [Fact]
    public void OpType_Field_of_the_hooked_type_is_read_from_the_assembly_being_patched()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("ldarg_0"), Ins("ldfld", OpType.Field, "Harness|C|Field"), Ins("pop")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(method, "ldarg.0", "ldfld System.Int32 C::Field", "pop", "nop", "ret");
        var field = Assert.IsAssignableFrom<FieldReference>(Inserted(method, 1).Operand);
        Assert.Same(method.Module, field.Module);
    }

    [Fact]
    public void OpType_Field_of_another_type_and_a_nested_type_resolve_by_assembly_and_type_name()
    {
        var run = Run(
            "Iv",
            HookHarness.Modify(0, [Ins("ldfld", OpType.Field, "Harness|Other|F"), Ins("ldsfld", OpType.Field, "Harness|Other|S"), Ins("ldfld", OpType.Field, "Harness|Outer/Inner|Z")]));

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        Assert.Equal(["ldfld System.Int32 Other::F", "ldsfld System.Int32 Other::S", "ldfld System.Int32 Outer/Inner::Z"], Lines(run.Method).Take(3));
    }

    [Fact]
    public void OpType_Field_in_a_generic_type_of_its_own_refers_to_the_open_type_through_its_own_parameters()
    {
        var run = HookHarness.Run(_source, "Gen`1", "Own", [HookHarness.Modify(0, [Ins("ldarg_0"), Ins("ldfld", OpType.Field, "Harness|Gen`1|Value"), Ins("pop")], typeName: "Gen`1")]);

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        var field = Assert.IsAssignableFrom<FieldReference>(Inserted(run.Method, 1).Operand);
        var declaring = Assert.IsType<GenericInstanceType>(field.DeclaringType);
        Assert.Same(run.Method.DeclaringType, declaring.ElementType);
        Assert.Same(run.Method.DeclaringType.GenericParameters[0], Assert.Single(declaring.GenericArguments));
        Assert.Equal("Value", field.Name);
    }

    [Fact]
    public void OpType_Field_that_does_not_exist_fails_and_names_it()
    {
        var run = Run("Iv", HookHarness.Modify(0, [Ins("ldfld", OpType.Field, "Harness|Other|Missing")]));

        var result = Assert.Single(run.Results);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains("Missing", result.Reason, StringComparison.Ordinal);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.ReferenceResolutionFailed);
        Assert.Equal(2, run.Weaver.Instructions.Count);
    }

    [Fact]
    public void OpType_Field_in_an_assembly_that_does_not_exist_fails_with_a_resolution_diagnostic()
    {
        var run = Run("Iv", HookHarness.Modify(0, [Ins("ldfld", OpType.Field, "Nowhere|Other|F")]));

        var result = Assert.Single(run.Results);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains("Nowhere", result.Reason, StringComparison.Ordinal);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.ReferenceResolutionFailed && d.Hook == run.Results[0].Id);
    }

    [Fact]
    public void OpType_Method_with_a_signature_picks_the_overload_by_parameter_types()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("call", OpType.Method, "Harness|Other|Hit(System.Runtime|System.Int32)")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal("call System.Void Other::Hit(System.Int32)", Lines(method)[0]);
    }

    [Fact]
    public void OpType_Method_with_two_parameters_splits_them_at_the_commas()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("call", OpType.Method, "Harness|Other|Cat(System.Runtime|System.String, System.Runtime|System.String)")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal("call System.String Other::Cat(System.String,System.String)", Lines(method)[0]);
    }

    [Fact]
    public void OpType_Method_with_empty_parentheses_takes_no_parameters()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("call", OpType.Method, "Harness|Other|Inst()")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal("call System.Void Other::Inst()", Lines(method)[0]);
    }

    [Fact]
    public void OpType_Method_without_parentheses_takes_the_first_method_of_that_name()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("call", OpType.Method, "Harness|Other|Hit")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal("call System.Void Other::Hit(System.Int32)", Lines(method)[0]);
    }

    [Fact]
    public void OpType_Method_with_a_signature_that_matches_no_overload_fails()
    {
        var (_, result) = Apply("Iv", HookHarness.Modify(0, [Ins("call", OpType.Method, "Harness|Other|Hit(System.Runtime|System.String)")]));

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains("Hit", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void OpType_Method_with_a_generic_argument_in_brackets_builds_a_generic_instance_method()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("call", OpType.Method, "Harness|Other|Id[System.Runtime|System.Int32]")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        var generic = Assert.IsType<GenericInstanceMethod>(Inserted(method, 0).Operand);
        Assert.Equal("Id", generic.ElementMethod.Name);
        Assert.Equal("System.Int32", Assert.Single(generic.GenericArguments).FullName);
    }

    [Fact]
    public void OpType_Method_in_a_generic_type_instance_substitutes_its_parameters_without_changing_the_definition()
    {
        var run = Run("Iv", HookHarness.Modify(0, [Ins("call", OpType.Method, "Harness|Gen`1[System.Runtime|System.Int32]|Put")]));

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        var reference = Assert.IsAssignableFrom<MethodReference>(Inserted(run.Method, 0).Operand);
        var declaring = Assert.IsType<GenericInstanceType>(reference.DeclaringType);
        Assert.Equal("Gen`1", declaring.ElementType.Name);
        Assert.Equal("System.Int32", Assert.Single(declaring.GenericArguments).FullName);
        Assert.Equal("System.Int32", Assert.Single(reference.Parameters).ParameterType.FullName);

        // The legacy code edited the definition it found; here that definition is the assembly being patched.
        var put = run.Assembly.MainModule.GetType("Gen`1").Methods.Single(m => m.Name == "Put");
        Assert.True(put.Parameters[0].ParameterType.IsGenericParameter);
        Assert.Same(run.Assembly.MainModule.GetType("Gen`1"), put.DeclaringType);
    }

    [Fact]
    public void OpType_Method_in_a_generic_type_instance_keeps_the_return_type_as_the_generic_parameter_like_the_legacy_tool()
    {
        // Legacy substituted the parameters of the method and left its return type as the type's generic parameter (!0).
        var run = Run("Iv", HookHarness.Modify(0, [Ins("call", OpType.Method, "Harness|Gen`1[System.Runtime|System.Int32]|Get")]));

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        var reference = Assert.IsAssignableFrom<MethodReference>(Inserted(run.Method, 0).Operand);
        var returnType = Assert.IsType<GenericParameter>(reference.ReturnType);
        Assert.Equal(GenericParameterType.Type, returnType.Type);
        Assert.Equal(0, returnType.Position);
    }

    [Fact]
    public void OpType_Method_that_does_not_exist_fails()
    {
        var (_, result) = Apply("Iv", HookHarness.Modify(0, [Ins("call", OpType.Method, "Harness|Other|Missing")]));

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains("Missing", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void OpType_Method_with_a_type_that_does_not_exist_fails()
    {
        var (_, result) = Apply("Iv", HookHarness.Modify(0, [Ins("call", OpType.Method, "Harness|Nope|Hit")]));

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains("Nope", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void OpType_Method_without_a_member_part_fails_instead_of_throwing()
    {
        var (_, result) = Apply("Iv", HookHarness.Modify(0, [Ins("call", OpType.Method, "Harness|Other")]));

        Assert.Equal(HookOutcome.Failed, result.Outcome);
    }

    [Fact]
    public void An_Oxide_Core_operand_resolves_against_the_assembly_the_Oxide_interface_was_read_from()
    {
        // Oxide.Core is not in the folder the loader reads: the project may name it by a path of its own.
        var run = Run("Iv", HookHarness.Modify(0, [Ins("call", OpType.Method, "Oxide.Core|Oxide.Core.Interface|CallHook(System.Runtime|System.String)")]), oxideCoreInFolder: false);

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        Assert.Equal("call System.Object Oxide.Core.Interface::CallHook(System.String)", Lines(run.Method)[0]);
    }

    [Fact]
    public void OpType_Type_makes_a_type_reference()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("ldnull"), Ins("isinst", OpType.Type, "Harness|Other"), Ins("pop")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal("isinst Other", Lines(method)[1]);
    }

    [Fact]
    public void OpType_Type_of_a_primitive_is_imported_from_the_named_assembly()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("ldc_i4_0"), Ins("box", OpType.Type, "System.Runtime|System.Int32"), Ins("pop")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        var type = Assert.IsAssignableFrom<TypeReference>(Inserted(method, 1).Operand);
        Assert.Equal("System.Int32", type.FullName);
        Assert.Equal("System.Runtime", type.Scope.Name);
    }

    [Fact]
    public void OpType_Type_with_generic_arguments_builds_a_generic_instance()
    {
        var (method, result) = Apply("Iv", HookHarness.Modify(0, [Ins("ldnull"), Ins("isinst", OpType.Type, "Harness|Gen`1[System.Runtime|System.Int32]"), Ins("pop")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        var generic = Assert.IsType<GenericInstanceType>(Inserted(method, 1).Operand);
        Assert.Equal("Gen`1", generic.ElementType.Name);
        Assert.Equal("System.Int32", Assert.Single(generic.GenericArguments).FullName);
    }

    [Fact]
    public void OpType_Type_that_does_not_exist_fails()
    {
        var (_, result) = Apply("Iv", HookHarness.Modify(0, [Ins("isinst", OpType.Type, "Harness|Nope")]));

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains("Nope", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void OpType_Generic_has_no_meaning_and_fails_as_in_the_legacy_tool()
    {
        var run = Run("Iv", HookHarness.Modify(0, [Ins("call", OpType.Generic, "Harness|Other|Id")]));

        var result = Assert.Single(run.Results);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains("Generic", result.Reason, StringComparison.Ordinal);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.InvalidInstructionOperand);
    }

    // ---- operand and opcode errors ----

    [Fact]
    public void Modify_with_an_unknown_opcode_returns_Failed_with_the_opcode_name()
    {
        var run = Run("Iv", HookHarness.Modify(0, [Ins("nop"), Ins("frobnicate")]));

        var result = Assert.Single(run.Results);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains("frobnicate", result.Reason, StringComparison.Ordinal);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.UnknownOpCode && d.Message.Contains("frobnicate", StringComparison.Ordinal));
        Assert.Equal(2, run.Weaver.Instructions.Count);
    }

    [Fact]
    public void Opcode_names_are_the_lower_case_Cecil_field_names()
    {
        var (_, wrongCase) = Apply("Iv", HookHarness.Modify(0, [Ins("Ldarg_0")]));
        var (_, dotted) = Apply("Iv", HookHarness.Modify(0, [Ins("ldarg.0")]));

        // Legacy looked the name up in a dictionary of lower-cased field names, exactly as written.
        Assert.Equal(HookOutcome.Failed, wrongCase.Outcome);
        Assert.Equal(HookOutcome.Failed, dotted.Outcome);
    }

    [Theory]
    [InlineData("ldc_i4", OpType.Int32, "abc")]
    [InlineData("ldc_i4", OpType.Int32, 5000000000L)]
    [InlineData("ldc_i4", OpType.Int32, null)]
    [InlineData("br_s", OpType.None, null)]
    [InlineData("ldarg_0", OpType.Int32, 1L)]
    [InlineData("ldstr", OpType.String, null)]
    public void An_operand_that_is_missing_malformed_or_does_not_fit_the_opcode_fails_with_nothing_changed(string opCode, OpType opType, object? operand)
    {
        var run = Run("Iv", HookHarness.Modify(0, [Ins("nop"), Ins(opCode, opType, operand)]));

        Assert.Equal(HookOutcome.Failed, Assert.Single(run.Results).Outcome);
        Assert.Equal(2, run.Weaver.Instructions.Count);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.InvalidInstructionOperand);
    }

    [Fact]
    public void A_hook_that_fails_halfway_leaves_the_weaver_as_it_was()
    {
        var run = Run("WithLocal", HookHarness.Modify(3, [Ins("ldloc_s", OpType.Variable, 0L), Ins("call", OpType.Method, "Harness|Other|Missing")], removeCount: 1));

        Assert.Equal(HookOutcome.Failed, Assert.Single(run.Results).Outcome);
        var original = Original("WithLocal");
        Assert.Equal(original.Length, run.Weaver.Instructions.Count);
        Assert.Equal(2, run.Weaver.Variables.Count);
    }

    [Fact]
    public void The_Modify_applier_refuses_a_hook_of_another_kind()
    {
        var applier = new ModifyHookApplier();
        var run = Run("Iv", HookHarness.Modify(0, []));
        var context = new HookApplyContext(run.Assembly, run.Method, run.Weaver, null, new Oxide.Patcher.Assemblies.AssemblyLoader(run.Store, new DiagnosticList()), new Dictionary<HookId, HookDefinition>(), new DiagnosticList());

        var result = applier.Apply(HookHarness.Simple(), context);

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Equal(typeof(ModifyHook), applier.HookType);
    }

    // ---- locals ----

    [Fact]
    public void A_store_to_a_local_that_does_not_exist_adds_a_local_of_the_type_the_previous_call_returned()
    {
        var run = Run("Cl", HookHarness.Modify(4, [Ins("stloc_0"), Ins("ldloc_0")]));

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        var local = Assert.Single(run.Method.Body.Variables);
        Assert.Equal("System.String", local.VariableType.FullName);
        Assert.Equal(["call System.String Other::Cat(System.String,System.String)", "stloc.0", "ldloc.0", "pop", "ret"], Lines(run.Method).Skip(3));
    }

    [Fact]
    public void A_store_to_a_new_local_after_an_instruction_of_the_same_hook_takes_that_instructions_type()
    {
        var run = Run(
            "Iv",
            HookHarness.Modify(0, [Ins("ldstr", OpType.String, "a"), Ins("ldstr", OpType.String, "b"), Ins("call", OpType.Method, "Harness|Other|Cat(System.Runtime|System.String,System.Runtime|System.String)"), Ins("stloc_s", OpType.Variable, 0L), Ins("ldloc_0"), Ins("pop")]));

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        var local = Assert.Single(run.Method.Body.Variables);
        Assert.Equal("System.String", local.VariableType.FullName);
        Assert.Same(local, Inserted(run.Method, 3).Operand);
    }

    [Fact]
    public void A_store_to_an_existing_local_adds_none()
    {
        var run = Run("WithLocal", HookHarness.Modify(3, [Ins("ldnull"), Ins("stloc_1")]));

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        Assert.Equal(2, run.Method.Body.Variables.Count);
    }

    [Fact]
    public void A_store_to_a_new_local_without_a_typed_previous_instruction_adds_none()
    {
        // Legacy could only infer the type from a call, field or type operand; otherwise the store is left to refer to a missing local.
        var run = Run("Iv", HookHarness.Modify(0, [Ins("ldnull"), Ins("stloc_0")]));

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        Assert.Empty(run.Method.Body.Variables);
    }

    // ---- branches, switch tables, sequences ----

    [Fact]
    public void A_branch_to_the_injection_point_is_redirected_to_the_first_inserted_instruction()
    {
        var original = Original("Branch");
        var branch = original.Select((line, i) => (line, i)).First(x => ConditionalBranch().IsMatch(x.line));
        var target = int.Parse(branch.line[(branch.line.IndexOf(' ', StringComparison.Ordinal) + 1)..], CultureInfo.InvariantCulture);

        var (method, result) = Apply("Branch", HookHarness.Modify(target, [Ins("nop")]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        var lines = Lines(method);
        Assert.Equal(original.Length + 1, lines.Length);
        Assert.Equal(branch.line, lines[branch.i]);
        Assert.Equal("nop", lines[target]);
        Assert.Equal(original[target], lines[target + 1]);
    }

    [Fact]
    public void A_hook_that_does_not_go_on_into_the_handler_it_is_injected_in_front_of_never_runs_and_a_warning_says_so()
    {
        const string Source = "public class C { public static void Use(int a) { } public static void Go() { try { Use(1); } finally { Use(2); } } }";
        var vanilla = HookHarness.Run(Source, "C", "Go", []).Method.Body;
        var start = vanilla.Instructions.IndexOf(vanilla.ExceptionHandlers[0].HandlerStart);

        var returns = HookHarness.Run(Source, "C", "Go", [HookHarness.Modify(start, [Ins("ret")])]);
        var goesOn = HookHarness.Run(Source, "C", "Go", [HookHarness.Modify(start, [Ins("nop")])]);

        var warning = Assert.Single(returns.Diagnostics, d => d.Code == DiagnosticCodes.InjectionAtJumpTarget);
        Assert.Contains("never runs", warning.Message, StringComparison.Ordinal);
        Assert.Empty(goesOn.Diagnostics);
    }

    [Fact]
    public void A_switch_case_that_jumps_to_the_injection_point_is_not_redirected_and_a_warning_says_so()
    {
        var original = Original("Sw");
        var table = original.First(line => line.StartsWith("switch [", StringComparison.Ordinal));
        var target = int.Parse(table["switch [".Length..].Split(',')[0], CultureInfo.InvariantCulture);

        var run = Run("Sw", HookHarness.Modify(target, [Ins("nop")]));

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        var warning = Assert.Single(run.Diagnostics, d => d.Code == DiagnosticCodes.InjectionAtJumpTarget);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Equal(run.Results[0].Id, warning.Hook);
        // The case still points at the original instruction, which moved down by one.
        Assert.Equal(target + 1, int.Parse(Lines(run.Method).First(l => l.StartsWith("switch [", StringComparison.Ordinal))["switch [".Length..].Split(',')[0], CultureInfo.InvariantCulture));
    }

    // ---- jumps to removed instructions (the legacy tool left them pointing at the removed instruction; Cecil wrote its stale offset) ----

    private static int BranchTarget(string line) =>
        int.Parse(line[(line.IndexOf(' ', StringComparison.Ordinal) + 1)..], CultureInfo.InvariantCulture);

    private static (int Index, int Target) FirstConditionalBranch(string[] lines)
    {
        var branch = lines.Select((line, i) => (line, i)).First(x => ConditionalBranch().IsMatch(x.line));

        return (branch.i, BranchTarget(branch.line));
    }

    [Fact]
    public void A_branch_to_the_second_removed_instruction_lands_on_the_second_inserted_instruction_when_the_hook_replaces_in_place()
    {
        // The real Rust hook OnPlayerUnvanished removes six instructions and inserts six; branches elsewhere target its second one and rely on
        // the legacy stale-offset behaviour: the same place in the replacement.
        var original = Original("Branch");
        var (index, target) = FirstConditionalBranch(original);

        var (method, result) = Apply("Branch", HookHarness.Modify(target - 1, [Ins("nop"), Ins("nop")], removeCount: 2));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        var lines = Lines(method);
        Assert.Equal(original.Length, lines.Length);
        Assert.Equal(target, BranchTarget(lines[index]));
        Assert.Equal("nop", lines[target]);
    }

    [Fact]
    public void A_branch_to_the_first_removed_instruction_still_lands_on_the_first_inserted_instruction()
    {
        var original = Original("Branch");
        var (index, target) = FirstConditionalBranch(original);

        var run = Run("Branch", HookHarness.Modify(target, [Ins("nop"), Ins("nop")], removeCount: 2));

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        Assert.Equal(target, BranchTarget(Lines(run.Method)[index]));
        Assert.DoesNotContain(run.Diagnostics, d => d.Code == DiagnosticCodes.RemovedJumpTargetWithoutReplacement);
    }

    [Fact]
    public void A_switch_case_that_jumps_to_the_second_removed_instruction_lands_on_the_second_inserted_instruction()
    {
        var original = Original("Sw");
        var table = original.First(line => line.StartsWith("switch [", StringComparison.Ordinal))["switch [".Length..].TrimEnd(']').Split(',').Select(t => int.Parse(t, CultureInfo.InvariantCulture)).ToArray();

        var (method, result) = Apply("Sw", HookHarness.Modify(table[1] - 1, [Ins("nop"), Ins("nop")], removeCount: 2));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        var after = Lines(method).First(line => line.StartsWith("switch [", StringComparison.Ordinal))["switch [".Length..].TrimEnd(']').Split(',').Select(t => int.Parse(t, CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(table, after);
    }

    [Fact]
    public void A_branch_to_a_removed_instruction_without_an_inserted_counterpart_runs_the_start_of_the_hook_and_a_warning_says_so()
    {
        var original = Original("Branch");
        var (index, target) = FirstConditionalBranch(original);

        var run = Run("Branch", HookHarness.Modify(target - 1, [Ins("nop")], removeCount: 2));

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        Assert.Equal(target - 1, BranchTarget(Lines(run.Method)[index]));
        var warning = Assert.Single(run.Diagnostics, d => d.Code == DiagnosticCodes.RemovedJumpTargetWithoutReplacement);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Equal(run.Results[0].Id, warning.Hook);
    }

    [Fact]
    public void Two_Modify_hooks_on_one_weaver_see_each_others_instructions()
    {
        var run = HookHarness.Run(_source, "C", "Iv", [HookHarness.Modify(0, [Ins("ldnull"), Ins("pop")], name: "First"), HookHarness.Modify(2, [Ins("ldc_i4_1"), Ins("pop")], name: "Second")]);

        Assert.All(run.Results, r => Assert.Equal(HookOutcome.Applied, r.Outcome));
        IlAssert.MethodIs(run.Method, "ldnull", "pop", "ldc.i4.1", "pop", "nop", "ret");
    }

    [Fact]
    public void ArgumentOverride_is_documentation_and_does_not_change_the_instructions()
    {
        // Legacy only read it to write docs.json (DocsHook); applying a hook never looked at it.
        var plain = Apply("Iv", HookHarness.Modify(0, [Ins("ldnull"), Ins("pop")]));
        var overridden = Apply("Iv", HookHarness.Modify(0, [Ins("ldnull"), Ins("pop")], argumentOverride: "player:object"));

        Assert.Equal(HookOutcome.Applied, overridden.Result.Outcome);
        Assert.Equal(Lines(plain.Method), Lines(overridden.Method));
    }

    // ---- shared loader ----

    [Fact]
    public void Modify_does_not_re_read_the_assembly_for_every_Field_operand()
    {
        var one = Run("Iv", HookHarness.Modify(0, [Ins("ldfld", OpType.Field, "Harness|Other|F")]));
        var many = Run(
            "Iv",
            HookHarness.Modify(0, [Ins("ldfld", OpType.Field, "Harness|Other|F"), Ins("ldsfld", OpType.Field, "Harness|Other|S"), Ins("ldfld", OpType.Field, "Harness|C|Field"), Ins("ldfld", OpType.Field, "Harness|Outer/Inner|Z"), Ins("ldfld", OpType.Field, "Harness|Other|F"), Ins("call", OpType.Method, "Harness|Other|Hit")]));

        Assert.Equal(HookOutcome.Applied, Assert.Single(one.Results).Outcome);
        Assert.Equal(HookOutcome.Applied, Assert.Single(many.Results).Outcome);
        // Every file is opened once, however many operands name it (legacy re-read and re-parsed the assembly per Field operand).
        Assert.Equal(one.Store.OpenReadCount, many.Store.OpenReadCount);
    }
}
