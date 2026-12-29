using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Patching;

public sealed class ProtectedRegionsTests
{
    private const string _source = """
        public class C
        {
            public static int A;
            public static int M(bool x) { try { if (x) return 1; return 2; } catch { return 3; } }
            public static void V(bool x) { try { if (x) A = 1; } catch { A = 3; } }
            public static void F() { try { A = 1; } finally { A = 2; } }
            public static int Plain(int x) { return x + 1; }
        }
        """;

    /// <summary>
    /// Weaves <paramref name="emit"/> at <paramref name="position"/> chosen from the method's only handler, like an applier would.
    /// </summary>
    private static WeaverTestMethod Woven(string method, Func<ExceptionHandler, Instruction> position, params Func<ILWeaver, Instruction>[] emit)
    {
        var test = WeaverTestMethod.Compile(_source, "C", method);
        var weaver = test.Weaver();
        weaver.Pointer = weaver.Instructions.IndexOf(position(weaver.ExceptionHandlers.Single())) + 1;
        foreach (var create in emit)
        {
            weaver.Add(create(weaver));
        }

        weaver.Apply(test.Body);

        return test;
    }

    private static Instruction Ret(ILWeaver weaver) => Instruction.Create(OpCodes.Ret);

    private static bool IsInside(MethodBody body, Instruction instruction)
    {
        var index = body.Instructions.IndexOf(instruction);
        int At(Instruction? i) => i is null ? body.Instructions.Count : body.Instructions.IndexOf(i);

        return body.ExceptionHandlers.Any(h =>
            (index >= At(h.TryStart) && index < At(h.TryEnd)) ||
            (index >= At(h.HandlerStart) && index < At(h.HandlerEnd)) ||
            (h.FilterStart is not null && index >= At(h.FilterStart) && index < At(h.HandlerStart)));
    }

    [Fact]
    public void Early_return_inside_try_becomes_leave_to_a_single_exit()
    {
        using var test = Woven("M", h => h.TryStart!, _ => ILWeaver.Ldc_I4_n(7), Ret);
        var body = test.Body;
        var locals = body.Variables.Count;
        body.InitLocals = false;

        var fixedReturns = ProtectedRegions.LeaveProtectedRegionsBeforeReturning(test.Method, out var unfixable);

        Assert.Equal(1, fixedReturns);
        Assert.Equal(0, unfixable);
        Assert.Equal(locals + 1, body.Variables.Count);
        Assert.True(body.InitLocals);
        var result = body.Variables[^1];
        Assert.Equal("System.Int32", result.VariableType.FullName);
        var exitStart = body.Instructions[^2];
        Assert.Equal(Code.Ldloc, exitStart.OpCode.Code);
        Assert.Same(result, exitStart.Operand);
        Assert.Equal(Code.Ret, body.Instructions[^1].OpCode.Code);

        var stored = body.Instructions.Single(i => i.OpCode.Code == Code.Stloc && i.Operand == result);
        Assert.Equal(Code.Ldc_I4_7, stored.Previous.OpCode.Code);
        Assert.Equal(Code.Leave, stored.Next.OpCode.Code);
        Assert.Same(exitStart, stored.Next.Operand);
        Assert.DoesNotContain(body.Instructions, i => i.OpCode.Code == Code.Ret && IsInside(body, i));
        Assert.DoesNotContain(body.Instructions, i => i.OpCode.Code is Code.Leave_S or Code.Br_S or Code.Brtrue_S or Code.Brfalse_S);

        var (reread, method) = test.RoundTrip();
        using (reread)
        {
            Assert.Equal(IlAssert.Dump(test.Method), IlAssert.Dump(method));
        }
    }

    [Fact]
    public void Early_return_in_a_void_method_becomes_leave_to_a_final_ret()
    {
        using var test = Woven("V", h => h.TryStart!, Ret);
        var locals = test.Body.Variables.Count;

        var fixedReturns = ProtectedRegions.LeaveProtectedRegionsBeforeReturning(test.Method, out var unfixable);

        Assert.Equal((1, 0), (fixedReturns, unfixable));
        Assert.Equal(locals, test.Body.Variables.Count);
        var exit = test.Body.Instructions[^1];
        Assert.Equal(Code.Ret, exit.OpCode.Code);
        var leave = test.Body.Instructions[test.Body.Instructions.IndexOf(test.Body.ExceptionHandlers[0].TryStart) + 1];
        Assert.Equal(Code.Leave, leave.OpCode.Code);
        Assert.Same(exit, leave.Operand);
    }

    [Fact]
    public void A_return_inside_a_catch_block_is_moved_out_too()
    {
        using var test = Woven("V", h => h.HandlerStart!, Ret);

        Assert.Equal(1, ProtectedRegions.LeaveProtectedRegionsBeforeReturning(test.Method, out var unfixable));
        Assert.Equal(0, unfixable);
        Assert.DoesNotContain(test.Body.Instructions, i => i.OpCode.Code == Code.Ret && IsInside(test.Body, i));
    }

    [Fact]
    public void Returns_inside_finally_are_counted_as_unfixable_not_rewritten()
    {
        using var test = Woven("F", h => h.HandlerStart!, Ret);
        var finallyReturn = test.Body.Instructions.First(i => i.OpCode.Code == Code.Ret);
        var before = IlAssert.Dump(test.Method);

        var fixedReturns = ProtectedRegions.LeaveProtectedRegionsBeforeReturning(test.Method, out var unfixable);

        Assert.Equal((0, 1), (fixedReturns, unfixable));
        Assert.Equal(Code.Ret, finallyReturn.OpCode.Code);
        Assert.Equal(before, IlAssert.Dump(test.Method));
    }

    [Fact]
    public void A_fixable_and_an_unfixable_return_in_one_method_are_counted_apart()
    {
        using var test = WeaverTestMethod.Compile(_source, "C", "F");
        var weaver = test.Weaver();
        var handler = weaver.ExceptionHandlers.Single();
        weaver.Pointer = weaver.Instructions.IndexOf(handler.HandlerStart!) + 1;
        var inFinally = weaver.Add(Instruction.Create(OpCodes.Ret));
        weaver.Pointer = weaver.Instructions.IndexOf(handler.TryStart!) + 1;
        var inTry = weaver.Add(Instruction.Create(OpCodes.Ret));
        weaver.Apply(test.Body);

        var fixedReturns = ProtectedRegions.LeaveProtectedRegionsBeforeReturning(test.Method, out var unfixable);

        Assert.Equal((1, 1), (fixedReturns, unfixable));
        Assert.Equal(Code.Ret, inFinally.OpCode.Code);
        Assert.Equal(Code.Leave, inTry.OpCode.Code);
    }

    [Fact]
    public void A_return_in_a_filter_expression_is_unfixable()
    {
        using var test = WeaverTestMethod.Build((il, m) =>
        {
            var tryStart = il.Create(OpCodes.Nop);
            var filterStart = il.Create(OpCodes.Pop);
            var handlerStart = il.Create(OpCodes.Pop);
            var end = il.Create(OpCodes.Ret);
            il.Append(tryStart);
            il.Emit(OpCodes.Leave_S, end);
            il.Append(filterStart);
            il.Emit(OpCodes.Ret);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Endfilter);
            il.Append(handlerStart);
            il.Emit(OpCodes.Leave_S, end);
            il.Append(end);
            m.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Filter)
            {
                TryStart = tryStart,
                TryEnd = filterStart,
                FilterStart = filterStart,
                HandlerStart = handlerStart,
                HandlerEnd = end,
            });
        });

        Assert.Equal(0, ProtectedRegions.LeaveProtectedRegionsBeforeReturning(test.Method, out var unfixable));
        Assert.Equal(1, unfixable);
        Assert.Equal(Code.Leave_S, test.Body.Instructions[1].OpCode.Code); // nothing rewritten, not even branch forms
    }

    [Fact]
    public void Methods_without_handlers_or_without_a_body_are_left_alone()
    {
        using var plain = WeaverTestMethod.Compile(_source, "C", "Plain");
        var before = IlAssert.Dump(plain.Method);
        Assert.Equal(0, ProtectedRegions.LeaveProtectedRegionsBeforeReturning(plain.Method, out var unfixable));
        Assert.Equal(0, unfixable);
        Assert.Equal(before, IlAssert.Dump(plain.Method));

        var bodiless = new MethodDefinition("X", MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual, plain.Module.TypeSystem.Void);
        plain.Method.DeclaringType.Methods.Add(bodiless);
        Assert.Equal(0, ProtectedRegions.LeaveProtectedRegionsBeforeReturning(bodiless, out unfixable));
        Assert.Equal(0, unfixable);
    }

    [Fact]
    public void A_handler_that_runs_to_the_end_of_the_method_ends_at_the_new_exit()
    {
        using var test = WeaverTestMethod.Build((il, m) =>
        {
            var tryStart = il.Create(OpCodes.Ret);
            var handlerStart = il.Create(OpCodes.Pop);
            il.Append(tryStart);
            il.Append(handlerStart);
            il.Emit(OpCodes.Rethrow);
            m.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
            {
                TryStart = tryStart,
                TryEnd = handlerStart,
                HandlerStart = handlerStart,
                HandlerEnd = null,
                CatchType = m.Module.TypeSystem.Object,
            });
        });

        Assert.Equal(1, ProtectedRegions.LeaveProtectedRegionsBeforeReturning(test.Method, out _));

        var body = test.Body;
        Assert.Same(body.Instructions[^1], body.ExceptionHandlers[0].HandlerEnd);
        Assert.Equal(["leave 3", "pop", "rethrow", "ret"], IlAssert.Dump(test.Method).Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }
}
