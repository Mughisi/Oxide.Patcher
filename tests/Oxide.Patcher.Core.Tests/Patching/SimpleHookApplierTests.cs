using System.Globalization;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Verification.Il;
using Xunit;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The Simple hook applier against hand-derived expectations of the legacy algorithm (<c>legacy/src/OpjData/Hooks/Simple.cs</c>):
/// the same instructions in the same order. Method IL is the Roslyn Debug build of <see cref="_source"/>.
/// </summary>
public sealed partial class SimpleHookApplierTests
{
    private const string _source = """
        public struct S { public int X; }
        public class Base { public int BaseField; public string Name { get; set; } }
        public class C : Base
        {
            public int Field;
            public static void V() { }
            public void Iv() { }
            public bool B(int x) { return x > 0; }
            public string R(string s) { return s; }
            public int I(int x) { return x; }
            public static int Si(int x) { return x; }
            public void WithLocals(int x) { int a = x; string b = "q"; Field = a; }
            public void Struct(S s, ref int r, out int o, string t) { o = 1; }
            public void Try() { try { Field = 1; } finally { Field = 2; } Field = 3; }
            public T Gen<T>(T value) { return value; }
            public int Loop(int n) { int s = 0; while (s < n) { s++; } return s; }
            public int Call(int x) { var s = x.ToString(); return s.Length; }
            public void Chain(C c) { }
            public void Early(int x) { if (x == 0) return; Field = x; }
            public void Many(object a, object b, object c, object d, object e, object f, object g, object h, object i) { }
            public int Ini { get; init; }
            public void MakeInit() { var c = new C { Ini = 1 }; }
            public int Sw(int x) { switch (x) { case 0: return 10; case 1: return 20; case 2: return 30; default: return 0; } }
            public void TryReturn(int x) { try { Field = x; } catch (System.Exception) { Field = 0; } }
        }
        """;

    private static string CallHook(int objects) =>
        "call System.Object Oxide.Core.Interface::CallHook(System.String" + string.Concat(Enumerable.Repeat(",System.Object", objects)) + ")";

    private static string[] Lines(MethodDefinition method) =>
        IlAssert.Dump(method).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static (MethodDefinition Method, HookResult Result) Apply(string method, SimpleHook hook) =>
        HookHarness.Apply(_source, "C", method, hook);

    private static string[] Original(string method)
    {
        // The unpatched listing: compile again and dump.
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(_source, "Original")));

        return Lines(assembly.MainModule.GetType("C").Methods.Single(m => m.Name == method));
    }

    /// <summary>
    /// The original listing with <paramref name="injected"/> inserted at <paramref name="at"/>: branches to <paramref name="at"/> keep the number (they now reach the first injected instruction), branches further on move by the inserted count.
    /// </summary>
    private static string[] InsertAt(string[] original, int at, params string[] injected)
    {
        var remap = BranchOperand();
        string Map(string line)
        {
            var match = remap.Match(line);
            if (!match.Success)
            {
                return line;
            }

            var target = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);

            return target > at ? match.Groups[1].Value + " " + (target + injected.Length).ToString(CultureInfo.InvariantCulture) : line;
        }

        return [.. original.Take(at).Select(Map), .. injected, .. original.Skip(at).Select(Map)];
    }

    [GeneratedRegex(@"^((?:br|brtrue|brfalse|leave|beq)(?:\.s)?) (\d+)$")]
    private static partial Regex BranchOperand();

    private static void AssertStartsWith(MethodDefinition method, params string[] expected) =>
        Assert.Equal(expected, Lines(method).Take(expected.Length));

    // ---- ArgumentBehavior ----

    [Fact]
    public void ArgumentBehavior_None_calls_the_one_argument_overload()
    {
        var (method, result) = Apply("Iv", HookHarness.Simple());

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(method, "ldstr \"OnTest\"", CallHook(0), "pop", "nop", "ret");
    }

    [Fact]
    public void ArgumentBehavior_JustThis_passes_this_and_calls_the_two_argument_overload()
    {
        var (method, result) = Apply("Iv", HookHarness.Simple(argumentBehavior: ArgumentBehavior.JustThis));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(method, "ldstr \"OnTest\"", "ldarg.0", CallHook(1), "pop", "nop", "ret");
    }

    [Fact]
    public void ArgumentBehavior_JustThis_passes_nothing_in_a_static_method()
    {
        var (method, _) = Apply("V", HookHarness.Simple(argumentBehavior: ArgumentBehavior.JustThis));

        IlAssert.MethodIs(method, "ldstr \"OnTest\"", CallHook(0), "pop", "nop", "ret");
    }

    [Fact]
    public void ArgumentBehavior_JustParams_boxes_value_types()
    {
        var (method, result) = Apply("I", HookHarness.Simple(argumentBehavior: ArgumentBehavior.JustParams));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(
            method,
            "ldstr \"OnTest\"", "ldarg.1", "box System.Int32", CallHook(1), "pop",
            "nop", "ldarg.1", "stloc.0", "br.s 9", "ldloc.0", "ret");
    }

    [Fact]
    public void ArgumentBehavior_JustParams_in_a_static_method_numbers_the_arguments_from_zero()
    {
        var (method, _) = Apply("Si", HookHarness.Simple(argumentBehavior: ArgumentBehavior.JustParams));

        AssertStartsWith(method, "ldstr \"OnTest\"", "ldarg.0", "box System.Int32", CallHook(1), "pop");
    }

    [Fact]
    public void ArgumentBehavior_All_passes_this_and_every_parameter_but_out_parameters_dereferencing_by_ref_ones()
    {
        var (method, result) = Apply("Struct", HookHarness.Simple(argumentBehavior: ArgumentBehavior.All));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        AssertStartsWith(
            method,
            "ldstr \"OnTest\"", "ldarg.0", "ldarg.1", "box S", "ldarg.2", "ldobj System.Int32", "box System.Int32", "ldarg.s A_3",
            CallHook(4), "pop", "nop");
    }

    [Fact]
    public void ArgumentBehavior_UseArgumentString_pushes_each_expression()
    {
        var (method, result) = Apply("WithLocals", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: "this, a0, l1"));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        AssertStartsWith(method, "ldstr \"OnTest\"", "ldarg.0", "ldarg.1", "box System.Int32", "ldloc.1", CallHook(3), "pop", "nop");
    }

    [Fact]
    public void UseArgumentString_pushes_null_for_empty_slots_and_literals_for_true_and_false()
    {
        var (method, _) = Apply("Iv", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: "this,,true, false, null"));

        AssertStartsWith(
            method,
            "ldstr \"OnTest\"", "ldarg.0", "ldnull", "ldc.i4.1", "box System.Boolean", "ldc.i4.0", "box System.Boolean", "ldnull", CallHook(5), "pop");
    }

    [Fact]
    public void UseArgumentString_dereferences_and_boxes_a_by_ref_value_type_parameter()
    {
        var (method, _) = Apply("Struct", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: "a0, a1, a3"));

        AssertStartsWith(method, "ldstr \"OnTest\"", "ldarg.1", "box S", "ldarg.2", "ldobj System.Int32", "box System.Int32", "ldarg.s A_3", CallHook(3), "pop");
    }

    [Fact]
    public void UseArgumentString_this_is_null_in_a_static_method()
    {
        var (method, _) = Apply("V", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: "this"));

        AssertStartsWith(method, "ldstr \"OnTest\"", "ldnull", CallHook(1), "pop");
    }

    [Fact]
    public void UseArgumentString_follows_fields_properties_and_methods_of_the_type_and_its_bases()
    {
        var (method, result) = Apply("Chain", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: "a0.Field, a0.BaseField, a0.Name, a0.Name.Length, a0.ToString()"));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        AssertStartsWith(
            method,
            "ldstr \"OnTest\"",
            "ldarg.1", "ldfld System.Int32 C::Field", "box System.Int32",
            "ldarg.1", "ldfld System.Int32 Base::BaseField", "box System.Int32",
            "ldarg.1", "callvirt System.String Base::get_Name()",
            "ldarg.1", "callvirt System.String Base::get_Name()", "callvirt System.Int32 System.String::get_Length()", "box System.Int32",
            "ldarg.1", "callvirt System.String System.Object::ToString()",
            CallHook(5), "pop");
    }

    [Fact]
    public void UseArgumentString_with_an_unknown_member_returns_Failed_and_leaves_the_method_unchanged()
    {
        var (method, result) = Apply("Chain", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: "a0.Nope"));

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains("Nope", result.Reason, StringComparison.Ordinal);
        Assert.Equal(Original("Chain"), Lines(method));
    }

    [Theory]
    [InlineData("a5")]
    [InlineData("l9")]
    [InlineData("a0, x1")]
    public void UseArgumentString_with_an_invalid_reference_returns_Failed(string argumentString)
    {
        var (method, result) = Apply("Iv", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: argumentString));

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.False(string.IsNullOrEmpty(result.Reason));
        Assert.Equal(Original("Iv"), Lines(method));
    }

    [Fact]
    public void UseArgumentString_with_an_unreadable_string_reports_the_parse_error_as_a_diagnostic()
    {
        var run = HookHarness.Run(_source, "C", "Iv", [HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: "bogus")]);

        Assert.Equal(HookOutcome.Failed, run.Results[0].Outcome);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.InvalidArgumentToken);
    }

    [Fact]
    public void A_call_result_argument_stores_the_call_result_in_a_new_local_after_the_call()
    {
        var run = HookHarness.Run(_source, "C", "Call", [HookHarness.Simple(injectionIndex: 6, argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: "this, r3")]);

        Assert.Equal(HookOutcome.Applied, run.Results[0].Outcome);
        IlAssert.MethodIs(
            run.Method,
            "nop",
            "ldarga.s A_0",
            "call System.String System.Int32::ToString()",
            "stloc.s V_2",
            "ldloc.s V_2",
            "stloc.0",
            "ldloc.0",
            "callvirt System.Int32 System.String::get_Length()",
            "ldstr \"OnTest\"", "ldarg.0", "ldloc.2", CallHook(2), "pop",
            "stloc.1",
            "br.s 15",
            "ldloc.1",
            "ret");
    }

    [Fact]
    public void A_call_result_argument_that_names_no_call_becomes_null_with_a_warning()
    {
        var run = HookHarness.Run(_source, "C", "Call", [HookHarness.Simple(injectionIndex: 6, argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: "this, r1, r99")]);

        Assert.Equal(HookOutcome.Applied, run.Results[0].Outcome);
        Assert.Equal(2, run.Diagnostics.Count(d => d.Code == DiagnosticCodes.InvalidCallsite && d.Severity == Severity.Warning));
        IlAssert.MethodIs(run.Method, InsertAt(Original("Call"), 6, "ldstr \"OnTest\"", "ldarg.0", "ldnull", "ldnull", CallHook(3), "pop"));
    }

    // ---- CallHook overloads ----

    [Fact]
    public void More_arguments_than_fixed_overloads_use_the_array_overload()
    {
        var (method, result) = Apply("Many", HookHarness.Simple(argumentBehavior: ArgumentBehavior.JustParams));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        var lines = Lines(method);
        Assert.Equal(["ldstr \"OnTest\"", "ldc.i4.s 9", "newarr System.Object", "dup", "ldc.i4.0", "ldarg.1", "stelem.ref"], lines.Take(7));
        Assert.Equal(9, lines.Count(l => l == "stelem.ref"));
        Assert.Equal(["call System.Object Oxide.Core.Interface::CallHook(System.String,System.Object[])", "pop", "nop", "ret"], lines.TakeLast(4));
    }

    [Fact]
    public void A_missing_Oxide_Core_fails_the_hook_with_a_reason()
    {
        var run = HookHarness.Run(_source, "C", "Iv", [HookHarness.Simple()], withOxideCore: false);

        Assert.Equal(HookOutcome.Failed, run.Results[0].Outcome);
        Assert.Contains("Oxide.Core", run.Results[0].Reason, StringComparison.Ordinal);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.OxideCoreUnavailable);
        Assert.Equal(Original("Iv"), Lines(run.Method));
    }

    // ---- ReturnBehavior ----

    [Fact]
    public void ReturnBehavior_Continue_discards_the_result()
    {
        var (method, _) = Apply("B", HookHarness.Simple(returnBehavior: ReturnBehavior.Continue));

        IlAssert.MethodIs(method, InsertAt(Original("B"), 0, "ldstr \"OnTest\"", CallHook(0), "pop"));
    }

    [Theory]
    [InlineData(ReturnBehavior.ExitWhenValidType)]
    [InlineData(ReturnBehavior.ExitWhenNonNull)]
    public void Exit_behaviors_on_a_void_method_return_when_the_hook_result_is_not_null(ReturnBehavior behavior)
    {
        var (method, result) = Apply("Iv", HookHarness.Simple(returnBehavior: behavior));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(method, "ldstr \"OnTest\"", CallHook(0), "ldnull", "beq.s 5", "ret", "nop", "ret");
    }

    [Theory]
    [InlineData(ReturnBehavior.ExitWhenValidType)]
    [InlineData(ReturnBehavior.ExitWhenNonNull)]
    public void Exit_behaviors_on_a_reference_type_return_the_hook_result_when_it_has_the_return_type(ReturnBehavior behavior)
    {
        var (method, result) = Apply("R", HookHarness.Simple(returnBehavior: behavior));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(
            method,
            "ldstr \"OnTest\"", CallHook(0), "stloc.1", "ldloc.1", "isinst System.String", "ldnull", "beq.s 10", "ldloc.1", "unbox.any System.String", "ret",
            "nop", "ldarg.1", "stloc.0", "br.s 14", "ldloc.0", "ret");
    }

    [Fact]
    public void ExitWhenValidType_on_a_bool_method_returns_the_result_when_it_is_a_boxed_bool()
    {
        var (method, result) = Apply("B", HookHarness.Simple(returnBehavior: ReturnBehavior.ExitWhenValidType));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(
            method,
            "ldstr \"OnTest\"", CallHook(0), "stloc.1", "ldloc.1", "isinst System.Boolean", "ldnull", "beq.s 10", "ldloc.1", "unbox.any System.Boolean", "ret",
            "nop", "ldarg.1", "ldc.i4.0", "cgt", "stloc.0", "br.s 16", "ldloc.0", "ret");
    }

    [Fact]
    public void ExitWhenNonNull_on_a_bool_method_returns_false_for_a_non_bool_result()
    {
        var (method, result) = Apply("B", HookHarness.Simple(returnBehavior: ReturnBehavior.ExitWhenNonNull));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(
            method,
            "ldstr \"OnTest\"", CallHook(0), "stloc.1", "ldloc.1", "brfalse.s 13", "ldloc.1", "isinst System.Boolean", "brtrue.s 10", "ldc.i4.0", "ret",
            "ldloc V_1", "unbox.any System.Boolean", "ret",
            "nop", "ldarg.1", "ldc.i4.0", "cgt", "stloc.0", "br.s 19", "ldloc.0", "ret");
    }

    [Fact]
    public void ReturnBehavior_UseArgumentString_stores_the_result_in_a_local()
    {
        var (method, result) = Apply("B", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, returnBehavior: ReturnBehavior.UseArgumentString, argumentString: "this => l0"));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(
            method,
            "ldstr \"OnTest\"", "ldarg.0", CallHook(1), "stloc.1", "ldloc.1", "isinst System.Boolean", "ldnull", "beq.s 11", "ldloc.1", "unbox.any System.Boolean", "stloc.0",
            "nop", "ldarg.1", "ldc.i4.0", "cgt", "stloc.0", "br.s 17", "ldloc.0", "ret");
    }

    [Fact]
    public void ReturnBehavior_UseArgumentString_stores_the_result_in_a_value_type_parameter()
    {
        var (method, result) = Apply("I", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, returnBehavior: ReturnBehavior.UseArgumentString, argumentString: "this => a0"));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        AssertStartsWith(
            method,
            "ldstr \"OnTest\"", "ldarg.0", CallHook(1), "stloc.1", "ldloc.1", "isinst System.Int32", "brfalse.s 10", "ldloc.1", "unbox.any System.Int32", "starg A_0", "nop");
    }

    [Fact]
    public void ReturnBehavior_UseArgumentString_stores_the_result_through_a_by_ref_parameter()
    {
        var (method, _) = Apply("Struct", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, returnBehavior: ReturnBehavior.UseArgumentString, argumentString: "this => a1"));

        AssertStartsWith(
            method,
            "ldstr \"OnTest\"", "ldarg.0", CallHook(1), "stloc.0", "ldloc.0", "isinst System.Int32", "brfalse.s 11", "ldarg.2", "ldloc.0", "unbox.any System.Int32", "stobj System.Int32", "nop");
    }

    [Fact]
    public void ReturnBehavior_UseArgumentString_stores_the_result_in_a_reference_type_parameter_with_starg()
    {
        // The legacy code emitted ldarg and stobj here, which stores through an object reference as if it were an address.
        var (method, _) = Apply("Struct", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, returnBehavior: ReturnBehavior.UseArgumentString, argumentString: "this => a3"));

        AssertStartsWith(
            method,
            "ldstr \"OnTest\"", "ldarg.0", CallHook(1), "stloc.0", "ldloc.0", "isinst System.String", "brfalse.s 10", "ldloc.0", "unbox.any System.String", "starg A_3", "nop");
    }

    [Theory]
    [InlineData("ret")]
    [InlineData("return")]
    public void ReturnBehavior_UseArgumentString_ret_returns_the_result_when_it_has_the_return_type(string mapping)
    {
        var (method, result) = Apply("I", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, returnBehavior: ReturnBehavior.UseArgumentString, argumentString: "this => " + mapping));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        AssertStartsWith(
            method,
            "ldstr \"OnTest\"", "ldarg.0", CallHook(1), "stloc.1", "ldloc.1", "isinst System.Int32", "ldnull", "beq.s 11", "ldloc.1", "unbox.any System.Int32", "ret", "nop");
    }

    [Fact]
    public void ReturnBehavior_UseArgumentString_without_a_mapping_discards_the_result()
    {
        var (method, _) = Apply("Iv", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, returnBehavior: ReturnBehavior.UseArgumentString, argumentString: "this"));

        IlAssert.MethodIs(method, "ldstr \"OnTest\"", "ldarg.0", CallHook(1), "pop", "nop", "ret");
    }

    [Fact]
    public void ReturnBehavior_UseArgumentString_with_a_bad_mapping_target_fails_the_hook()
    {
        var (method, result) = Apply("Iv", HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, returnBehavior: ReturnBehavior.UseArgumentString, argumentString: "this => l7"));

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Equal(Original("Iv"), Lines(method));
    }

    [Fact]
    public void The_retired_ModifyRefArg_behavior_fails_the_hook()
    {
        var run = HookHarness.Run(_source, "C", "Iv", [HookHarness.Simple(returnBehavior: ReturnBehavior.ModifyRefArg)]);

        Assert.Equal(HookOutcome.Failed, run.Results[0].Outcome);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.RetiredReturnBehavior);
        Assert.Equal(Original("Iv"), Lines(run.Method));
    }

    // ---- Deprecation ----

    [Fact]
    public void Deprecated_hook_calls_CallDeprecatedHook_with_the_removal_date()
    {
        var hook = HookHarness.Simple(deprecation: new Deprecation("OnNew", new DateTime(2027, 3, 5, 0, 0, 0, DateTimeKind.Utc)));

        var (method, result) = Apply("Iv", hook);

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(
            method,
            "ldloca.s V_0", "ldc.i4 2027", "ldc.i4.s 3", "ldc.i4.s 5",
            "call System.Void System.DateTime::.ctor(System.Int32,System.Int32,System.Int32)",
            "ldstr \"OnTest\"", "ldstr \"OnNew\"", "ldloc V_0",
            "call System.Object Oxide.Core.Interface::CallDeprecatedHook(System.String,System.String,System.DateTime)",
            "pop", "nop", "ret");
        Assert.Equal("System.DateTime", method.Body.Variables[0].VariableType.FullName);
    }

    // ---- injection index, branches, shapes ----

    [Theory]
    [InlineData(4)] // the loop head: the backward branch must now reach the injected code
    [InlineData(10)] // the loop condition: the forward branch at the start must reach the injected code
    [InlineData(0)]
    public void Hook_inserted_at_the_start_the_middle_and_before_ret_redirects_branches_to_the_first_injected_instruction(int at)
    {
        var (method, result) = Apply("Loop", HookHarness.Simple(injectionIndex: at));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(method, InsertAt(Original("Loop"), at, "ldstr \"OnTest\"", CallHook(0), "pop"));
    }

    [Fact]
    public void Hook_before_a_ret_that_branches_target_redirects_those_branches()
    {
        var original = Original("Early");
        var ret = original.Length - 1;
        Assert.Equal("ret", original[ret]);
        Assert.Contains(original, l => l.EndsWith(" " + ret.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) && l.StartsWith("br", StringComparison.Ordinal));

        var (method, result) = Apply("Early", HookHarness.Simple(injectionIndex: ret));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(method, InsertAt(original, ret, "ldstr \"OnTest\"", CallHook(0), "pop"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(8)]
    [InlineData(99)]
    public void InjectionIndex_outside_the_body_returns_Failed_with_a_reason_and_leaves_the_method_unchanged(int index)
    {
        var run = HookHarness.Run(_source, "C", "B", [HookHarness.Simple(injectionIndex: index)]);

        Assert.Equal(HookOutcome.Failed, run.Results[0].Outcome);
        Assert.Contains("injection index", run.Results[0].Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.InjectionIndexOutOfRange);
        Assert.Equal(Original("B"), Lines(run.Method));
    }

    [Fact]
    public void The_index_one_past_the_last_instruction_is_out_of_range()
    {
        var count = Original("Iv").Length;

        var (_, result) = Apply("Iv", HookHarness.Simple(injectionIndex: count));

        Assert.Equal(HookOutcome.Failed, result.Outcome);
    }

    [Fact]
    public void Hook_on_a_generic_method_applies()
    {
        var (method, result) = Apply("Gen", HookHarness.Simple(argumentBehavior: ArgumentBehavior.JustParams));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        // A generic parameter is boxed (a no-op for reference types, required for value types); no real Rust hook has one.
        AssertStartsWith(method, "ldstr \"OnTest\"", "ldarg.1", "box T", CallHook(1), "pop", "nop");
    }

    // ---- member chains ending at a generic-typed member ----

    private const string _genericSource = """
        public class Item { }
        public class Wrap<U> { }
        public class Holder<T>
        {
            public T Value;
            public T Prop { get; set; }
            public T Get() { return Value; }
            public ref T RefGet() { return ref Value; }
            public int Count;
            public Item Other;
            public Wrap<T> All;
            public void Run() { }
        }
        public class Constrained<T> where T : class
        {
            public T Value;
            public void Run() { }
        }
        """;

    private static HookHarnessRun ApplyChain(string type, string chain)
    {
        var run = HookHarness.Run(_genericSource, type, "Run", [HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: chain)]);
        Assert.True(run.Results[0].Outcome == HookOutcome.Applied, run.Results[0].Reason);

        return run;
    }

    private static void AssertVerifies(HookHarnessRun run) =>
        Assert.Empty(new IlVerifier(run.Store).Verify(run.Assembly, [run.Method], TestContext.Current.CancellationToken));

    [Theory]
    [InlineData("this.Value", "ldfld")]
    [InlineData("this.Prop", "callvirt")]
    [InlineData("this.Get()", "callvirt")]
    public void A_member_chain_ending_at_a_generic_parameter_typed_member_is_boxed(string chain, string load)
    {
        var run = ApplyChain("Holder`1", chain);

        var lines = Lines(run.Method);
        var at = Array.FindIndex(lines, l => l.StartsWith(load, StringComparison.Ordinal));
        Assert.True(at > 0);
        Assert.Equal(["box T", CallHook(1)], lines.Skip(at + 1).Take(2));
        AssertVerifies(run); // ILVerify checks the generic body once; `box !0` is the valid form for T = struct
    }

    [Fact]
    public void A_by_ref_generic_return_is_dereferenced_before_the_box()
    {
        var run = ApplyChain("Holder`1", "this.RefGet()");

        AssertStartsWith(run.Method, "ldstr \"OnTest\"", "ldarg.0", "callvirt T& Holder`1<T>::RefGet()", "ldobj T", "box T", CallHook(1), "pop");
        AssertVerifies(run);
    }

    [Fact]
    public void A_class_constrained_generic_member_is_boxed_the_same_way()
    {
        var run = ApplyChain("Constrained`1", "this.Value");

        // For a reference type argument the box is a no-op at run time; the IL is the same as for the unconstrained type.
        AssertStartsWith(run.Method, "ldstr \"OnTest\"", "ldarg.0", "ldfld T Constrained`1<T>::Value", "box T", CallHook(1), "pop");
        AssertVerifies(run);
    }

    [Fact]
    public void A_member_chain_ending_at_a_value_type_is_still_boxed_with_its_own_type()
    {
        var run = ApplyChain("Holder`1", "this.Count");

        AssertStartsWith(run.Method, "ldstr \"OnTest\"", "ldarg.0", "ldfld System.Int32 Holder`1<T>::Count", "box System.Int32", CallHook(1), "pop");
        AssertVerifies(run);
    }

    [Theory]
    [InlineData("this.Other")]
    [InlineData("this.All")] // Wrap<!0> is a reference type: only a generic parameter itself or a value type is boxed
    public void A_member_chain_ending_at_a_reference_type_is_not_boxed(string chain)
    {
        var run = ApplyChain("Holder`1", chain);

        Assert.DoesNotContain(Lines(run.Method), l => l.StartsWith("box", StringComparison.Ordinal));
        AssertVerifies(run);
    }

    // ---- generic shapes: a static method, a nested type, a parameter owned by another type ----

    private const string _genericShapesSource = """
        public class Stat<T>
        {
            public T Value;
            public static void Peek(Stat<T> s) { }
        }
        public class Outer<T>
        {
            public class Inner
            {
                public T Item;
                public void Run() { }
            }
        }
        public class B<T> { public T Value; }
        public class D<T> : B<T> { public void Run() { } }
        """;

    private static HookHarnessRun ApplyShape(string type, string method, string chain)
    {
        var run = HookHarness.Run(_genericShapesSource, type, method, [HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: chain)]);
        Assert.True(run.Results[0].Outcome == HookOutcome.Applied, run.Results[0].Reason);

        return run;
    }

    [Fact]
    public void A_static_method_of_a_generic_type_reading_a_generic_typed_member_of_its_parameter_is_boxed()
    {
        // A static method of Stat<T> uses the type's own T, so the own-parameter rule applies exactly as in an instance method.
        var run = ApplyShape("Stat`1", "Peek", "a0.Value");

        AssertStartsWith(run.Method, "ldstr \"OnTest\"", "ldarg.0", "ldfld T Stat`1<T>::Value", "box T", CallHook(1), "pop");
        AssertVerifies(run);
    }

    [Fact]
    public void A_nested_generic_type_re_declares_its_parameters_and_its_members_are_referred_to_through_the_nested_instance()
    {
        // Cecil gives Outer<T>.Inner its own generic parameter T, so `box T` is the parameter of Inner (the declaring type of the hooked method).
        var run = ApplyShape("Outer`1/Inner", "Run", "this.Item");

        var lines = Lines(run.Method);
        var at = Array.FindIndex(lines, l => l.StartsWith("ldfld", StringComparison.Ordinal));
        Assert.True(at > 0);
        Assert.Matches(@"^ldfld T Outer`1/Inner<T>::Item$", lines[at]);
        Assert.Equal(["box T", CallHook(1)], lines.Skip(at + 1).Take(2));
        AssertVerifies(run);
    }

    [Fact]
    public void A_member_typed_by_a_parameter_of_another_generic_type_is_not_boxed_a_known_gap()
    {
        // Known gap, which this test expects: D<T> : B<T> reads this.Value, declared in B<T> as the parameter of B. That parameter is not the hooked method's own,
        // so no `box` is emitted (the chain does not track the base type's instantiation) and ILVerify rejects the result (a value is passed as an object without a box).
        var run = ApplyShape("D`1", "Run", "this.Value");

        Assert.DoesNotContain(Lines(run.Method), l => l.StartsWith("box", StringComparison.Ordinal));
        Assert.NotEmpty(new IlVerifier(run.Store).Verify(run.Assembly, [run.Method], TestContext.Current.CancellationToken));
    }

    // ---- Return mapping, void checks, reused call results, jump targets ----

    [Fact]
    public void A_malformed_return_mapping_is_ignored_with_a_warning_when_the_result_is_not_taken_from_the_string()
    {
        var run = HookHarness.Run(_source, "C", "B", [HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, returnBehavior: ReturnBehavior.Continue, argumentString: "this => bogus")]);

        Assert.Equal(HookOutcome.Applied, run.Results[0].Outcome);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.InvalidReturnMapping && d.Severity == Severity.Warning);
        IlAssert.MethodIs(run.Method, InsertAt(Original("B"), 0, "ldstr \"OnTest\"", "ldarg.0", CallHook(1), "pop"));
    }

    [Fact]
    public void A_malformed_return_mapping_fails_the_hook_when_the_result_is_taken_from_the_string()
    {
        var run = HookHarness.Run(_source, "C", "B", [HookHarness.Simple(argumentBehavior: ArgumentBehavior.UseArgumentString, returnBehavior: ReturnBehavior.UseArgumentString, argumentString: "this => bogus")]);

        Assert.Equal(HookOutcome.Failed, run.Results[0].Outcome);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.InvalidReturnMapping && d.Severity == Severity.Error);
    }

    [Fact]
    public void A_call_result_argument_whose_call_returns_void_modreq_is_null_with_a_warning()
    {
        var lines = Original("MakeInit");
        var call = Array.FindIndex(lines, l => l.StartsWith("callvirt", StringComparison.Ordinal) && l.Contains("set_Ini", StringComparison.Ordinal));
        Assert.True(call >= 0);

        // 1-based, as in an IL listing.
        var run = HookHarness.Run(_source, "C", "MakeInit", [HookHarness.Simple(injectionIndex: call + 1, argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: $"r{call + 1}")]);

        Assert.Equal(HookOutcome.Applied, run.Results[0].Outcome);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.InvalidCallsite && d.Message.Contains("void", StringComparison.Ordinal));
        IlAssert.MethodIs(run.Method, InsertAt(lines, call + 1, "ldstr \"OnTest\"", "ldnull", CallHook(1), "pop"));
    }

    [Fact]
    public void ReturnBehavior_Continue_on_a_reference_returning_method_discards_the_result()
    {
        var (method, _) = Apply("R", HookHarness.Simple(returnBehavior: ReturnBehavior.Continue));

        IlAssert.MethodIs(method, InsertAt(Original("R"), 0, "ldstr \"OnTest\"", CallHook(0), "pop"));
    }

    [Fact]
    public void A_call_result_used_twice_reuses_the_local_and_stores_and_loads_it_twice()
    {
        var run = HookHarness.Run(_source, "C", "Call", [HookHarness.Simple(injectionIndex: 6, argumentBehavior: ArgumentBehavior.UseArgumentString, argumentString: "this, r3, r3")]);

        Assert.Equal(HookOutcome.Applied, run.Results[0].Outcome);
        Assert.Equal(3, run.Method.Body.Variables.Count); // two of the method, one introduced
        IlAssert.MethodIs(
            run.Method,
            "nop",
            "ldarga.s A_0",
            "call System.String System.Int32::ToString()",
            "stloc.s V_2",
            "ldloc.s V_2",
            "stloc.s V_2",
            "ldloc.s V_2",
            "stloc.0",
            "ldloc.0",
            "callvirt System.Int32 System.String::get_Length()",
            "ldstr \"OnTest\"", "ldarg.0", "ldloc.2", "ldloc.2", CallHook(3), "pop",
            "stloc.1",
            "br.s 18",
            "ldloc.1",
            "ret");
    }

    [Fact]
    public void Injecting_at_an_instruction_a_switch_case_jumps_to_warns_and_changes_nothing_else()
    {
        var lines = Original("Sw");
        var target = int.Parse(lines.First(l => l.StartsWith("switch [", StringComparison.Ordinal))["switch [".Length..].Split([',', ']'])[0], CultureInfo.InvariantCulture);

        var run = HookHarness.Run(_source, "C", "Sw", [HookHarness.Simple(injectionIndex: target)]);

        Assert.Equal(HookOutcome.Applied, run.Results[0].Outcome);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.InjectionAtJumpTarget && d.Severity == Severity.Warning);
        Assert.Single(run.Diagnostics);
    }

    [Fact]
    public void Injecting_at_the_start_of_a_try_block_does_not_warn_because_the_hook_runs_there()
    {
        var vanilla = HookHarness.Run(_source, "C", "Try", []).Method.Body;
        var tryStart = vanilla.Instructions.IndexOf(vanilla.ExceptionHandlers[0].TryStart);

        var run = HookHarness.Run(_source, "C", "Try", [HookHarness.Simple(injectionIndex: tryStart)]);

        Assert.Equal(HookOutcome.Applied, run.Results[0].Outcome);
        Assert.DoesNotContain(run.Diagnostics, d => d.Code == DiagnosticCodes.InjectionAtJumpTarget);
    }

    [Fact]
    public void Injecting_at_an_ordinary_instruction_raises_no_jump_target_warning()
    {
        var run = HookHarness.Run(_source, "C", "Iv", [HookHarness.Simple()]);

        Assert.Empty(run.Diagnostics);
    }

    [Fact]
    public void A_hook_without_a_hook_name_or_with_a_deprecation_without_replacement_fails_with_a_diagnostic()
    {
        var unnamed = HookHarness.Run(_source, "C", "Iv", [HookHarness.Simple() with { HookName = null! }]);
        var noReplacement = HookHarness.Run(_source, "C", "Iv", [HookHarness.Simple(deprecation: new Deprecation(null!, new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)))]);

        Assert.All([unnamed, noReplacement], run =>
        {
            Assert.Equal(HookOutcome.Failed, run.Results[0].Outcome);
            Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.UnsupportedHookConfiguration);
        });
    }

    [Fact]
    public void Exit_when_valid_type_inside_a_try_block_produces_IL_the_runtime_accepts()
    {
        // The Simple hook emits a bare ret; the post-pass of commit 2db9f24 (ProtectedRegions) turns it into a leave.
        var run = HookHarness.Run(_source, "C", "TryReturn", [HookHarness.Simple(injectionIndex: 3, returnBehavior: ReturnBehavior.ExitWhenValidType)], leaveProtectedRegions: true);

        Assert.Equal(HookOutcome.Applied, run.Results[0].Outcome);
        var body = run.Method.Body;
        var handler = body.ExceptionHandlers.First(h => h.HandlerType == ExceptionHandlerType.Catch);
        var instructions = body.Instructions;
        var tryStart = instructions.IndexOf(handler.TryStart);
        var tryEnd = instructions.IndexOf(handler.TryEnd);
        Assert.DoesNotContain(instructions.Skip(tryStart).Take(tryEnd - tryStart), i => i.OpCode == OpCodes.Ret);
        Assert.Contains(instructions.Skip(tryStart).Take(tryEnd - tryStart), i => i.OpCode == OpCodes.Leave);
    }

    // ---- several hooks on one weaver ----

    [Fact]
    public void Several_hooks_on_one_method_share_the_weaver_and_each_sees_the_instructions_of_the_earlier_ones()
    {
        var first = HookHarness.Simple(hookName: "OnFirst");
        var second = HookHarness.Simple(hookName: "OnSecond");

        var run = HookHarness.Run(_source, "C", "Iv", [first, second]);

        Assert.All(run.Results, r => Assert.Equal(HookOutcome.Applied, r.Outcome));
        IlAssert.MethodIs(
            run.Method,
            "ldstr \"OnSecond\"", CallHook(0), "pop",
            "ldstr \"OnFirst\"", CallHook(0), "pop",
            "nop", "ret");
    }

    [Fact]
    public void IndexBase_Original_maps_to_the_instruction_even_after_an_earlier_hook_inserted_before_it()
    {
        var first = HookHarness.Simple(hookName: "OnFirst");
        var second = HookHarness.Simple(hookName: "OnSecond", injectionIndex: 1, indexBase: IndexBase.Original); // the ret of Iv

        var run = HookHarness.Run(_source, "C", "Iv", [first, second]);

        Assert.All(run.Results, r => Assert.Equal(HookOutcome.Applied, r.Outcome));
        IlAssert.MethodIs(
            run.Method,
            "ldstr \"OnFirst\"", CallHook(0), "pop",
            "nop",
            "ldstr \"OnSecond\"", CallHook(0), "pop",
            "ret");
    }

    [Fact]
    public void IndexBase_Original_on_an_instruction_an_earlier_change_removed_fails_and_leaves_the_weaver_untouched()
    {
        var run = HookHarness.Run(
            _source,
            "C",
            "Iv",
            [HookHarness.Simple(injectionIndex: 0, indexBase: IndexBase.Original)],
            prepare: weaver =>
            {
                weaver.Pointer = 0;
                Assert.True(weaver.RemoveAfter(1)); // the nop
            });

        Assert.Equal(HookOutcome.Failed, run.Results[0].Outcome);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.UnsupportedHookConfiguration);
        Assert.Equal(["ret"], run.Weaver.Instructions.Select(i => i.OpCode.Name));
    }

    [Fact]
    public void IndexBase_Original_follows_identity_not_count_when_one_instruction_was_removed_and_one_inserted()
    {
        void Swap(ILWeaver weaver)
        {
            weaver.Pointer = 0;
            Assert.True(weaver.RemoveAfter(1)); // the original nop goes ...
            weaver.Pointer = 0;
            weaver.Add(Instruction.Create(OpCodes.Nop)); // ... and a new one comes: the count is unchanged
        }

        var removed = HookHarness.Run(_source, "C", "Iv", [HookHarness.Simple(injectionIndex: 0, indexBase: IndexBase.Original)], prepare: Swap);
        Assert.Equal(HookOutcome.Failed, removed.Results[0].Outcome);

        var kept = HookHarness.Run(_source, "C", "Iv", [HookHarness.Simple(injectionIndex: 1, indexBase: IndexBase.Original)], prepare: Swap);
        Assert.Equal(HookOutcome.Applied, kept.Results[0].Outcome);
        IlAssert.MethodIs(kept.Method, "nop", "ldstr \"OnTest\"", CallHook(0), "pop", "ret");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public void IndexBase_Original_outside_the_original_body_fails(int index)
    {
        var run = HookHarness.Run(_source, "C", "Iv", [HookHarness.Simple(injectionIndex: index, indexBase: IndexBase.Original)]);

        Assert.Equal(HookOutcome.Failed, run.Results[0].Outcome);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.UnsupportedHookConfiguration);
    }

    [Fact]
    public void The_hook_applier_is_for_simple_hooks()
    {
        Assert.Equal(typeof(SimpleHook), new SimpleHookApplier().HookType);
    }
}
