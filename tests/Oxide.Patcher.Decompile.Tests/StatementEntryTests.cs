using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Decompile.Models;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// The rule that finds a statement's first instruction, on hand-written IL for shapes a compiler makes only in large methods.
/// </summary>
public class StatementEntryTests
{
    private static int? Find(int start, int[] own, bool innerBranches, bool isJump, Action<ILProcessor> write)
    {
        using var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("A", new Version(1, 0)), "A", ModuleKind.Dll);
        var module = assembly.MainModule;
        var method = new MethodDefinition("M", MethodAttributes.Static, module.TypeSystem.Void);
        method.Body.Variables.Add(new VariableDefinition(module.TypeSystem.Int32));
        write(method.Body.GetILProcessor());
        var il = method.Body.Instructions;
        for (var i = 0; i < il.Count; i++)
        {
            il[i].Offset = i * 10;
        }

        return StatementEntry.Find(il, StackDepths.Of(method.Body), start, il.Count, new PrintedCode([.. own.Select(i => i * 10)], innerBranches, isJump), out _);
    }

    private static void TailThenStatement(ILProcessor il)
    {
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc_0); // 1: the end of the statement before
        il.Emit(OpCodes.Ldloc_0); // 2: the statement
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
    }

    private static void ConditionThenStatement(ILProcessor il)
    {
        var after = il.Create(OpCodes.Ret);
        il.Emit(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Brfalse_S, after); // 1
        il.Emit(OpCodes.Ldloc_0); // 2: the statement
        il.Emit(OpCodes.Pop);
        il.Append(after);
    }

    [Fact]
    public void The_tail_of_the_statement_before_is_skipped() =>
        Assert.Equal(2, Find(1, [2, 3], false, false, TailThenStatement));

    [Fact]
    public void A_tail_the_statement_recorded_as_its_own_means_it_began_before_the_range() =>
        Assert.Null(Find(1, [1, 3], false, false, TailThenStatement));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void A_condition_before_the_recorded_code_is_the_statement_befores_unless_this_one_branches_too(int start)
    {
        Assert.Equal(2, Find(start, [2, 3], false, false, ConditionThenStatement));
        Assert.Null(Find(start, [2, 3], true, false, ConditionThenStatement));
    }

    [Fact]
    public void Complete_code_before_the_recorded_code_that_does_not_jump_away_leaves_the_entry_unknown() =>
        Assert.Null(Find(0, [2, 3], false, false, TailThenStatement));

    // The statement before is "c ? 0 : 1" and its value stays on the stack across this statement, as an optimiser does with a local it reads later.
    private static void ValueKeptAcrossTheStatement(ILProcessor il)
    {
        var whenTrue = il.Create(OpCodes.Ldc_I4_1);
        var statement = il.Create(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Brtrue_S, whenTrue);
        il.Emit(OpCodes.Ldc_I4_0); // 2
        il.Emit(OpCodes.Br_S, statement);
        il.Append(whenTrue); // 4: the stack is empty here, on one of the two paths only
        il.Append(statement); // 5
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
    }

    // "Use(x, c ? 1 : 0)": the conditional is inside the statement, which starts at the empty stack before it.
    private static void StatementWithAConditionalInside(ILProcessor il)
    {
        var whenTrue = il.Create(OpCodes.Ldc_I4_1);
        var join = il.Create(OpCodes.Add);
        il.Emit(OpCodes.Ldloc_0); // 0: the statement
        il.Emit(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Brtrue_S, whenTrue);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Br_S, join);
        il.Append(whenTrue);
        il.Append(join); // 6: recorded
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
    }

    [Fact]
    public void An_empty_stack_that_another_path_goes_around_is_not_the_entry() =>
        Assert.Null(Find(2, [5, 6], false, false, ValueKeptAcrossTheStatement));

    // The "in" of a "foreach" records nothing. Its range takes the loop condition of an array loop nested in it, and the outer "continue" lands behind that.
    [Fact]
    public void A_part_that_records_nothing_has_no_entry_when_another_path_lands_behind_it() =>
        Assert.Null(Find(1, [], false, false, il =>
        {
            var part = il.Create(OpCodes.Ldloc_0);
            var after = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Br_S, part); // 0: "continue"
            il.Emit(OpCodes.Ldloc_0); // 1: the inner loop's condition
            il.Emit(OpCodes.Brtrue_S, after);
            il.Append(part); // 3
            il.Emit(OpCodes.Pop);
            il.Append(after);
        }));

    [Fact]
    public void Jumps_within_the_statement_do_not_hide_its_entry() =>
        Assert.Equal(0, Find(0, [6, 7], true, false, StatementWithAConditionalInside));

    [Fact]
    public void A_range_without_any_recorded_instruction_has_no_entry() =>
        Assert.Null(Find(0, [77], false, false, TailThenStatement));

    [Fact]
    public void A_jump_statement_is_its_only_jump_and_unknown_among_several()
    {
        Assert.Equal(0, Find(0, [], false, true, il => il.Emit(OpCodes.Ret)));
        Assert.Null(Find(0, [], false, true, il =>
        {
            il.Emit(OpCodes.Endfinally);
            il.Emit(OpCodes.Ret);
        }));
        Assert.Null(Find(0, [], false, true, TailThenStatement));
    }
}
