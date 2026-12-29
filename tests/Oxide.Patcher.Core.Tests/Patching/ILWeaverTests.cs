using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Patching;

public sealed class ILWeaverTests
{
    private const string _tryFinally = """
        public class C
        {
            public static int A;
            public static void M() { try { A = 1; } finally { A = 2; } A = 3; }
        }
        """;

    private const string _shapes = """
        public class S
        {
            public static int M(int x, object o)
            {
                switch (x)
                {
                    case 0: return 10;
                    case 1: return 11;
                    case 2: return 12;
                    case 3: return 13;
                }
                if (x > 100) return -1;
                try { x += o.GetHashCode(); }
                catch (System.InvalidOperationException) when (x > 5) { x = 1; }
                catch { x = 2; }
                finally { x++; }
                return x;
            }
        }
        """;

    /// <summary>
    /// Asserts the weaver's bookkeeping matches a from-scratch recomputation (the legacy UpdateInstructions).
    /// </summary>
    internal static void AssertOffsetsAndLinks(ILWeaver weaver)
    {
        var offset = 0;
        for (var i = 0; i < weaver.Instructions.Count; i++)
        {
            var instruction = weaver.Instructions[i];
            Assert.Equal(offset, instruction.Offset);
            Assert.Same(i == 0 ? null : weaver.Instructions[i - 1], instruction.Previous);
            Assert.Same(i == weaver.Instructions.Count - 1 ? null : weaver.Instructions[i + 1], instruction.Next);
            offset += instruction.GetSize();
        }
    }

    private static WeaverTestMethod Nops(int count, Action<ILProcessor>? tail = null) =>
        WeaverTestMethod.Build((il, _) =>
        {
            for (var i = 0; i < count; i++)
            {
                il.Emit(OpCodes.Nop);
            }

            tail?.Invoke(il);
            il.Emit(OpCodes.Ret);
        });

    internal static Instruction Nop() => Instruction.Create(OpCodes.Nop);

    [Fact]
    public void Constructor_copies_the_body_and_starts_with_the_pointer_on_the_last_instruction()
    {
        using var method = WeaverTestMethod.Compile(_shapes, "S", "M");
        var original = method.Body.Instructions.ToArray();

        var weaver = method.Weaver();

        Assert.Equal(original.Length, weaver.Instructions.Count);
        Assert.Equal(original.Length - 1, weaver.Pointer);
        Assert.Equal(weaver.Pointer, weaver.OriginalPointer);
        Assert.Same(method.Module, weaver.Module);
        Assert.Equal(method.Body.Variables, weaver.Variables);
        for (var i = 0; i < original.Length; i++)
        {
            Assert.NotSame(original[i], weaver.Instructions[i]);
            Assert.Equal(original[i].OpCode, weaver.Instructions[i].OpCode);
            switch (original[i].Operand)
            {
                case Instruction target:
                    Assert.Same(weaver.Instructions[Array.IndexOf(original, target)], weaver.Instructions[i].Operand);
                    break;
                case Instruction[] table:
                    var copy = Assert.IsType<Instruction[]>(weaver.Instructions[i].Operand);
                    Assert.NotSame(table, copy);
                    Assert.Equal(table.Select(t => Array.IndexOf(original, t)), copy.Select(t => weaver.Instructions.IndexOf(t)));
                    break;
                default:
                    Assert.Same(original[i].Operand, weaver.Instructions[i].Operand);
                    break;
            }
        }

        Assert.Equal(method.Body.ExceptionHandlers.Count, weaver.ExceptionHandlers.Count);
        Assert.Contains(weaver.ExceptionHandlers, h => h.HandlerType == ExceptionHandlerType.Filter);
        for (var i = 0; i < weaver.ExceptionHandlers.Count; i++)
        {
            var (source, copy) = (method.Body.ExceptionHandlers[i], weaver.ExceptionHandlers[i]);
            Assert.NotSame(source, copy);
            Assert.Equal(source.HandlerType, copy.HandlerType);
            Assert.Same(source.CatchType, copy.CatchType);
            Assert.Equal(Array.IndexOf(original, source.TryStart), weaver.Instructions.IndexOf(copy.TryStart!));
            Assert.Equal(Array.IndexOf(original, source.TryEnd), weaver.Instructions.IndexOf(copy.TryEnd!));
            Assert.Equal(Array.IndexOf(original, source.HandlerStart), weaver.Instructions.IndexOf(copy.HandlerStart!));
            Assert.Equal(Array.IndexOf(original, source.HandlerEnd), weaver.Instructions.IndexOf(copy.HandlerEnd!));
            if (source.FilterStart is not null)
            {
                Assert.Equal(Array.IndexOf(original, source.FilterStart), weaver.Instructions.IndexOf(copy.FilterStart!));
            }
        }

        AssertOffsetsAndLinks(weaver);
    }

    [Fact]
    public void Weaving_nothing_and_applying_leaves_the_method_unchanged()
    {
        using var method = WeaverTestMethod.Compile(_shapes, "S", "M");
        var before = IlAssert.Dump(method.Method);

        method.Weaver().Apply(method.Body);

        Assert.Equal(before, IlAssert.Dump(method.Method));
        var (reread, roundTripped) = method.RoundTrip();
        using (reread)
        {
            Assert.Equal(before, IlAssert.Dump(roundTripped));
        }
    }

    [Fact]
    public void A_body_without_instructions_is_woven_and_applied_without_error()
    {
        using var method = WeaverTestMethod.Build((_, _) => { });

        var weaver = method.Weaver();
        weaver.Apply(method.Body);

        Assert.Empty(weaver.Instructions);
        Assert.Equal(-1, weaver.Pointer);
        Assert.False(weaver.RemoveAfter(1));
        Assert.Empty(method.Body.Instructions);
    }

    [Fact]
    public void Add_inserts_at_the_pointer_and_advances_it()
    {
        using var method = WeaverTestMethod.Build((il, _) =>
        {
            il.Emit(OpCodes.Nop);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ret);
        });
        var weaver = method.Weaver();
        var existing = weaver.Instructions[1];
        weaver.Pointer = 1;

        var first = weaver.Add(Instruction.Create(OpCodes.Ldc_I4_2));
        var second = weaver.Add(Instruction.Create(OpCodes.Pop));

        Assert.Equal(3, weaver.Pointer);
        Assert.Same(existing, weaver.Instructions[weaver.Pointer]);
        Assert.Equal(["nop", "ldc.i4.2", "pop", "ldc.i4.1", "pop", "ret"], weaver.Instructions.Select(i => i.OpCode.Name));
        Assert.Same(second, first.Next);
        Assert.Same(existing, second.Next);
        AssertOffsetsAndLinks(weaver);

        weaver.Pointer = weaver.Instructions.Count;
        weaver.Add(Nop());
        Assert.Equal("nop", weaver.Instructions[^1].OpCode.Name);
        AssertOffsetsAndLinks(weaver);
    }

    [Fact]
    public void Add_outside_the_body_throws_instead_of_corrupting_it()
    {
        using var method = Nops(2);
        var weaver = method.Weaver();

        weaver.Pointer = 4;
        Assert.Throws<ArgumentOutOfRangeException>(() => weaver.Add(Nop()));
        weaver.Pointer = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => weaver.Add(Nop()));
        Assert.Equal(3, weaver.Instructions.Count);
    }

    [Fact]
    public void AddAfter_and_Remove_keep_other_instructions_in_order()
    {
        using var method = WeaverTestMethod.Build((il, _) =>
        {
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Ret);
        });
        var weaver = method.Weaver();
        weaver.Pointer = 1;

        var added = weaver.AddAfter(1, Instruction.Create(OpCodes.Ldc_I4_5));

        Assert.Equal(["ldc.i4.0", "ldc.i4.1", "ldc.i4.5", "ldc.i4.2", "ret"], weaver.Instructions.Select(i => i.OpCode.Name));
        Assert.Equal(2, weaver.Pointer); // legacy: AddAfter advances the pointer wherever it inserted
        AssertOffsetsAndLinks(weaver);

        Assert.True(weaver.Remove(weaver.Instructions[1]));
        Assert.False(weaver.Remove(Nop()));
        Assert.Equal(["ldc.i4.0", "ldc.i4.5", "ldc.i4.2", "ret"], weaver.Instructions.Select(i => i.OpCode.Name));
        Assert.Same(added, weaver.Instructions[1]);
        AssertOffsetsAndLinks(weaver);
    }

    [Fact]
    public void RemoveAfter_removes_count_instructions_at_the_pointer_and_refuses_to_reach_the_last_one()
    {
        using var method = WeaverTestMethod.Build((il, _) =>
        {
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Ldc_I4_3);
            il.Emit(OpCodes.Ret);
        });
        var weaver = method.Weaver();
        weaver.Pointer = 1;

        Assert.False(weaver.RemoveAfter(4)); // legacy bound: Pointer + count must stay below Count
        Assert.Equal(5, weaver.Instructions.Count);
        Assert.True(weaver.RemoveAfter(0));
        Assert.True(weaver.RemoveAfter(2));

        Assert.Equal(["ldc.i4.0", "ldc.i4.3", "ret"], weaver.Instructions.Select(i => i.OpCode.Name));
        Assert.Equal(1, weaver.Pointer);
        AssertOffsetsAndLinks(weaver);
    }

    [Fact]
    public void Branch_targets_that_pointed_at_a_removed_instruction_move_to_the_next_one()
    {
        using var method = WeaverTestMethod.Build((il, m) =>
        {
            m.Parameters.Add(new ParameterDefinition(m.Module.TypeSystem.Int32));
            var firstRemoved = il.Create(OpCodes.Ldc_I4_1);
            var secondRemoved = il.Create(OpCodes.Pop);
            var after = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse_S, firstRemoved);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brtrue_S, secondRemoved);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Switch, new[] { firstRemoved, secondRemoved, after });
            il.Emit(OpCodes.Ldc_I4_0);
            il.Append(firstRemoved);
            il.Append(secondRemoved);
            il.Append(after);
        });
        var weaver = method.Weaver();
        weaver.Pointer = 7;

        Assert.True(weaver.RemoveAfter(2));

        var next = weaver.Instructions[weaver.Pointer];
        Assert.Equal(Code.Ret, next.OpCode.Code);
        Assert.Same(next, weaver.Instructions[1].Operand); // legacy: the first removed instruction's referrers
        Assert.Same(next, weaver.Instructions[3].Operand); // fixed: referrers of any removed instruction
        Assert.All(Assert.IsType<Instruction[]>(weaver.Instructions[5].Operand), t => Assert.Same(next, t)); // fixed: switch tables
        AssertOffsetsAndLinks(weaver);
    }

    [Fact]
    public void Enumerator_yields_every_instruction_exactly_once()
    {
        using var method = WeaverTestMethod.Compile(_shapes, "S", "M");
        var weaver = method.Weaver();

        var seen = new List<Instruction>();
        foreach (var instruction in weaver)
        {
            seen.Add(instruction);
        }

        Assert.Equal(weaver.Instructions, seen);
        Assert.Equal(weaver.Instructions.Count, weaver.Count());
    }

    [Fact]
    public void Stloc_n_and_Ldloc_n_use_the_short_forms_for_0_to_3_and_Stloc_s_otherwise_with_the_right_operand_type()
    {
        Assert.Equal(
            [Code.Stloc_0, Code.Stloc_1, Code.Stloc_2, Code.Stloc_3],
            Enumerable.Range(0, 4).Select(n => ILWeaver.Stloc_n(n).OpCode.Code));
        Assert.Equal(
            [Code.Ldloc_0, Code.Ldloc_1, Code.Ldloc_2, Code.Ldloc_3],
            Enumerable.Range(0, 4).Select(n => ILWeaver.Ldloc_n(n).OpCode.Code));
        Assert.All(Enumerable.Range(0, 4), n => Assert.Null(ILWeaver.Stloc_n(n).Operand));
        Assert.Equal(Code.Stloc_S, ILWeaver.Stloc_n(4).OpCode.Code);
        Assert.Equal(Code.Ldloc_S, ILWeaver.Ldloc_n(255).OpCode.Code);
        Assert.Equal(Code.Stloc, ILWeaver.Stloc_n(256).OpCode.Code);
        Assert.Equal(Code.Ldloc, ILWeaver.Ldloc_n(300).OpCode.Code);
        Assert.Throws<ArgumentOutOfRangeException>(() => ILWeaver.Stloc_n(-1));

        using var method = Nops(1);
        var weaver = method.Weaver();
        var locals = Enumerable.Range(0, 301).Select(_ => weaver.AddVariable(method.Module.TypeSystem.Int32)).ToArray();
        weaver.Pointer = 0;

        var stloc4 = weaver.Add(ILWeaver.Stloc_n(4));
        var ldloc300 = weaver.Add(ILWeaver.Ldloc_n(300));

        Assert.Same(locals[4], stloc4.Operand);
        Assert.Same(locals[300], ldloc300.Operand);
        weaver.Pointer = 0;
        Assert.Throws<ArgumentOutOfRangeException>(() => weaver.Add(ILWeaver.Stloc_n(301)));

        Assert.Equal(Code.Stloc_2, weaver.Stloc(locals[2]).OpCode.Code);
        var stlocS = weaver.Stloc(locals[200]);
        Assert.Equal(Code.Stloc_S, stlocS.OpCode.Code);
        Assert.Same(locals[200], stlocS.Operand);
        var ldlocLong = weaver.Ldloc(locals[256]);
        Assert.Equal(Code.Ldloc, ldlocLong.OpCode.Code);
        Assert.Same(locals[256], ldlocLong.Operand);
        AssertOffsetsAndLinks(weaver);
    }

    [Fact]
    public void Ldc_I4_n_and_Ldarg_pick_the_same_forms_as_the_legacy_weaver()
    {
        Assert.Equal(Code.Ldc_I4_0, ILWeaver.Ldc_I4_n(0).OpCode.Code);
        Assert.Equal(Code.Ldc_I4_8, ILWeaver.Ldc_I4_n(8).OpCode.Code);
        var minusOne = ILWeaver.Ldc_I4_n(-1); // legacy never used ldc.i4.m1
        Assert.Equal(Code.Ldc_I4_S, minusOne.OpCode.Code);
        Assert.Equal((sbyte)-1, minusOne.Operand);
        Assert.Equal((sbyte)127, ILWeaver.Ldc_I4_n(127).Operand);
        Assert.Equal(128, ILWeaver.Ldc_I4_n(128).Operand);
        Assert.Equal(Code.Ldc_I4, ILWeaver.Ldc_I4_n(-129).OpCode.Code);

        using var method = WeaverTestMethod.Build((_, m) =>
        {
            for (var i = 0; i < 300; i++)
            {
                m.Parameters.Add(new ParameterDefinition(m.Module.TypeSystem.Int32));
            }
        });
        var parameters = method.Method.Parameters;
        Assert.Equal(Code.Ldarg_0, ILWeaver.Ldarg(null).OpCode.Code);
        Assert.Equal(Code.Ldarg_3, ILWeaver.Ldarg(parameters[3]).OpCode.Code);
        var ldargS = ILWeaver.Ldarg(parameters[4]);
        Assert.Equal(Code.Ldarg_S, ldargS.OpCode.Code);
        Assert.Same(parameters[4], ldargS.Operand);
        Assert.Equal(Code.Ldarg, ILWeaver.Ldarg(parameters[256]).OpCode.Code);

        method.Body.GetILProcessor().Emit(OpCodes.Ret);
        var weaver = method.Weaver();
        weaver.Pointer = 0;
        var starg = weaver.Starg(parameters[1]);
        Assert.Equal(Code.Starg, starg.OpCode.Code); // legacy: always the long form
        Assert.Same(parameters[1], starg.Operand);
    }

    [Fact]
    public void Short_branches_are_promoted_to_long_form_when_injected_code_pushes_targets_out_of_range()
    {
        Instruction? forward = null;
        Instruction? outside = null;
        using var method = WeaverTestMethod.Build((il, _) =>
        {
            var target = il.Create(OpCodes.Nop);
            var end = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Br_S, target);
            il.Emit(OpCodes.Nop);
            il.Append(target);
            il.Emit(OpCodes.Br_S, end);
            il.Append(end);
        });
        var weaver = method.Weaver();
        forward = weaver.Instructions[0];
        outside = weaver.Instructions[3];
        weaver.Pointer = 1;

        for (var i = 0; i < 200; i++)
        {
            weaver.Add(Nop());
        }

        Assert.Equal(Code.Br, forward.OpCode.Code);
        Assert.Equal(Code.Br_S, outside.OpCode.Code);
        AssertOffsetsAndLinks(weaver);

        weaver.Apply(method.Body);
        var (reread, woven) = method.RoundTrip();
        using (reread)
        {
            Assert.Equal("br 202", IlAssert.Dump(woven).Split('\n')[0]);
        }
    }

    [Fact]
    public void Short_branches_are_promoted_at_the_legacy_thresholds_of_129_bytes_forward_and_126_back()
    {
        using var forwardMethod = WeaverTestMethod.Build((il, _) =>
        {
            var end = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Br_S, end);
            il.Emit(OpCodes.Nop);
            il.Append(end);
        });
        var forward = forwardMethod.Weaver();
        forward.Pointer = 1;
        for (var i = 0; i < 126; i++)
        {
            forward.Add(Nop());
        }

        Assert.Equal(Code.Br_S, forward.Instructions[0].OpCode.Code); // 129 bytes from branch start to target
        forward.Add(Nop());
        Assert.Equal(Code.Br, forward.Instructions[0].OpCode.Code);

        using var backwardMethod = WeaverTestMethod.Build((il, _) =>
        {
            var start = il.Create(OpCodes.Nop);
            il.Append(start);
            il.Emit(OpCodes.Nop);
            il.Emit(OpCodes.Br_S, start);
            il.Emit(OpCodes.Ret);
        });
        var backward = backwardMethod.Weaver();
        var loop = backward.Instructions[2];
        backward.Pointer = 1;
        for (var i = 0; i < 124; i++)
        {
            backward.Add(Nop());
        }

        Assert.Equal(Code.Br_S, loop.OpCode.Code); // 126 bytes back
        backward.Add(Nop());
        Assert.Equal(Code.Br, loop.OpCode.Code);
        AssertOffsetsAndLinks(backward);
    }

    [Fact]
    public void A_promoted_branch_stays_long_after_an_applier_redirects_it_closer()
    {
        // Legacy checks every short branch after each Add, against its target at that moment. A Simple or Modify
        // applier redirects branches from the old instruction to its first injected one only after its last Add,
        // so a branch promoted on the way stays long. The golden comparison depends on this timing.
        using var method = WeaverTestMethod.Build((il, _) =>
        {
            var end = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Br_S, end);
            il.Append(end);
        });
        var weaver = method.Weaver();
        var branch = weaver.Instructions[0];
        var existing = weaver.Instructions[1];
        weaver.Pointer = 1;

        var first = weaver.Add(Nop());
        for (var i = 0; i < 130; i++)
        {
            weaver.Add(Nop());
        }

        branch.Operand = first;
        weaver.Pointer = weaver.Instructions.Count;
        weaver.Add(Nop());

        Assert.Same(existing, weaver.Instructions[^2]);
        Assert.Equal(Code.Br, branch.OpCode.Code);
    }

    [Fact]
    public void A_short_branch_to_an_instruction_not_yet_added_is_checked_against_that_instructions_stale_offset()
    {
        // Legacy Simple.DealWithReturnValue adds `brtrue.s i2` before adding i2; a fresh instruction has offset 0,
        // so the branch is promoted as soon as it sits more than 126 bytes into the method.
        using var method = Nops(130);
        var weaver = method.Weaver();

        weaver.Pointer = 2;
        var near = weaver.Add(Instruction.Create(OpCodes.Brtrue_S, Nop()));
        weaver.Pointer = 129;
        var far = weaver.Add(Instruction.Create(OpCodes.Brtrue_S, Nop()));

        Assert.Equal(Code.Brtrue_S, near.OpCode.Code);
        Assert.Equal(Code.Brtrue, far.OpCode.Code);
    }

    [Fact]
    public void A_loop_back_edge_redirected_after_the_last_Add_is_promoted_by_Apply()
    {
        // Loop head at 0, back edge `br.s 0` at offset 120. A hook at the loop head adds 7 bytes, then (like the legacy
        // Simple and Modify appliers, after their last Add) redirects referrers of the old head to its first instruction:
        // the back edge becomes 127 bytes, one more than br.s can encode, with no later Add to re-check it.
        using var method = WeaverTestMethod.Build((il, _) =>
        {
            var head = il.Create(OpCodes.Nop);
            il.Append(head);
            for (var i = 0; i < 23; i++)
            {
                il.Emit(OpCodes.Ldc_I4, 1000 + i);
            }

            for (var i = 0; i < 4; i++)
            {
                il.Emit(OpCodes.Nop);
            }

            il.Emit(OpCodes.Br_S, head);
            il.Emit(OpCodes.Ret);
        });
        var weaver = method.Weaver();
        var backEdge = weaver.Instructions[^2];
        Assert.Equal(120, backEdge.Offset);
        var existing = weaver.Instructions[0];
        weaver.Pointer = 0;
        var first = weaver.Add(Instruction.Create(OpCodes.Ldstr, "hook"));
        weaver.Add(Instruction.Create(OpCodes.Pop));
        weaver.Add(Nop());
        Assert.Equal(Code.Br_S, backEdge.OpCode.Code); // still 120 bytes back to the old head
        foreach (var instruction in weaver.Instructions.Where(i => i.Operand == existing))
        {
            instruction.Operand = first;
        }

        weaver.Apply(method.Body);

        Assert.Equal(Code.Br, backEdge.OpCode.Code);
        var (reread, woven) = method.RoundTrip();
        using (reread)
        {
            Assert.Equal("br 0", IlAssert.Dump(woven).Split('\n', StringSplitOptions.RemoveEmptyEntries)[^2]);
        }
    }

    [Fact]
    public void Apply_promotion_cascades_when_promoting_one_branch_pushes_another_out_of_range()
    {
        // A: br.s at 0 exactly 129 bytes before its target (the forward limit). B, inside A's span, is redirected far
        // away without an Add; promoting B adds 3 bytes inside A's span, so A must be promoted too.
        using var method = WeaverTestMethod.Build((il, _) =>
        {
            var target = il.Create(OpCodes.Nop);
            var far = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Br_S, target);
            il.Emit(OpCodes.Br_S, target);
            for (var i = 0; i < 25; i++)
            {
                il.Emit(OpCodes.Ldc_I4, i);
            }

            il.Append(target);
            for (var i = 0; i < 40; i++)
            {
                il.Emit(OpCodes.Ldc_I4, i);
            }

            il.Append(far);
        });
        var weaver = method.Weaver();
        var (a, b) = (weaver.Instructions[0], weaver.Instructions[1]);
        Assert.Equal(129, ((Instruction)a.Operand).Offset);
        b.Operand = weaver.Instructions[^1];

        weaver.Apply(method.Body);

        Assert.Equal(Code.Br, b.OpCode.Code);
        Assert.Equal(Code.Br, a.OpCode.Code);
        var (reread, woven) = method.RoundTrip();
        using (reread)
        {
            var lines = IlAssert.Dump(woven).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal("br 27", lines[0]);
            Assert.Equal("br 68", lines[1]);
        }
    }

    [Fact]
    public void Apply_leaves_short_branches_that_are_in_range_alone()
    {
        using var method = WeaverTestMethod.Build((il, _) =>
        {
            var end = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Br_S, end);
            for (var i = 0; i < 25; i++)
            {
                il.Emit(OpCodes.Ldc_I4, i);
            }

            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Nop);
            il.Append(end);
        });
        var weaver = method.Weaver();
        Assert.Equal(129, weaver.Instructions[^1].Offset); // exactly the forward limit

        weaver.Apply(method.Body);

        Assert.Equal(Code.Br_S, method.Body.Instructions[0].OpCode.Code);
    }

    [Fact]
    public void Exception_handler_boundaries_follow_inserted_and_removed_instructions()
    {
        using var method = WeaverTestMethod.Compile(_tryFinally, "C", "M");
        var weaver = method.Weaver();
        var handler = Assert.Single(weaver.ExceptionHandlers);
        var (tryStart, tryEnd, handlerStart, afterHandler) = (handler.TryStart!, handler.TryEnd!, handler.HandlerStart!, handler.HandlerEnd!);

        // Inserted right after `endfinally`: the handler end moves to the new instruction so it stays outside the finally.
        weaver.Pointer = weaver.Instructions.IndexOf(afterHandler);
        var afterFinally = weaver.Add(Nop());
        Assert.Same(afterFinally, handler.HandlerEnd);
        Assert.Equal(Code.Endfinally, afterFinally.Previous.OpCode.Code);

        // Inserted inside the try block: boundaries are instructions, so the new one is inside the region.
        weaver.Pointer = weaver.Instructions.IndexOf(tryStart) + 1;
        var insideTry = weaver.Add(Nop());
        var index = weaver.Instructions.IndexOf(insideTry);
        Assert.InRange(index, weaver.Instructions.IndexOf(tryStart) + 1, weaver.Instructions.IndexOf(tryEnd) - 1);

        // Inserted at the first instruction of the try block: legacy puts it before the region.
        weaver.Pointer = weaver.Instructions.IndexOf(tryStart);
        var beforeTry = weaver.Add(Nop());
        Assert.Same(tryStart, handler.TryStart);
        Assert.True(weaver.Instructions.IndexOf(beforeTry) < weaver.Instructions.IndexOf(handler.TryStart!));
        Assert.Same(handlerStart, handler.HandlerStart);
        AssertOffsetsAndLinks(weaver);

        // Removing a boundary instruction removes the handler and its try block (legacy RemoveAfter).
        var count = weaver.Instructions.Count;
        var tryLength = weaver.Instructions.IndexOf(tryEnd) - weaver.Instructions.IndexOf(tryStart);
        weaver.Pointer = weaver.Instructions.IndexOf(tryStart);
        Assert.True(weaver.RemoveAfter(1));
        Assert.Empty(weaver.ExceptionHandlers);
        Assert.Equal(count - tryLength, weaver.Instructions.Count);
        Assert.Same(handlerStart, weaver.Instructions[weaver.Pointer]);
        AssertOffsetsAndLinks(weaver);
    }

    [Fact]
    public void Appending_after_a_final_endfinally_moves_a_handler_end_at_the_end_of_the_method()
    {
        // Legacy indexed past the end here and threw; the handler that ran to the end of the method now ends at the new instruction.
        using var method = WeaverTestMethod.Build((il, m) =>
        {
            var tryStart = il.Create(OpCodes.Nop);
            var handlerStart = il.Create(OpCodes.Nop);
            il.Append(tryStart);
            il.Emit(OpCodes.Leave_S, handlerStart);
            il.Append(handlerStart);
            il.Emit(OpCodes.Endfinally);
            m.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
            {
                TryStart = tryStart,
                TryEnd = handlerStart,
                HandlerStart = handlerStart,
                HandlerEnd = null,
            });
        });
        var weaver = method.Weaver();
        weaver.Pointer = weaver.Instructions.Count;

        var appended = weaver.Add(Instruction.Create(OpCodes.Ret));

        Assert.Same(appended, Assert.Single(weaver.ExceptionHandlers).HandlerEnd);
    }

    [Fact]
    public void Apply_writes_instructions_variables_and_handlers_back_and_the_method_passes_ILVerify_baseline()
    {
        using var method = WeaverTestMethod.Compile(_tryFinally, "C", "M");
        var weaver = method.Weaver();
        var local = weaver.AddVariable(method.Module.TypeSystem.Int32, "unused name");
        var field = (FieldReference)weaver.Instructions.First(i => i.OpCode == OpCodes.Stsfld).Operand;
        weaver.Pointer = 0;
        weaver.Add(ILWeaver.Ldc_I4_n(42));
        weaver.Stloc(local);
        weaver.Ldloc(local);
        weaver.Add(Instruction.Create(OpCodes.Stsfld, field));

        weaver.Apply(method.Body);

        Assert.Same(local, Assert.Single(method.Body.Variables));
        Assert.Equal(weaver.Instructions, method.Body.Instructions);
        Assert.Equal(weaver.ExceptionHandlers, method.Body.ExceptionHandlers);
        var (reread, woven) = method.RoundTrip();
        using (reread)
        {
            IlAssert.MethodIs(
                woven,
                "ldc.i4.s 42",
                "stloc.0",
                "ldloc.0",
                "stsfld System.Int32 C::A",
                "nop",
                "nop",
                "ldc.i4.1",
                "stsfld System.Int32 C::A",
                "nop",
                "leave.s 15",
                "nop",
                "ldc.i4.2",
                "stsfld System.Int32 C::A",
                "nop",
                "endfinally",
                "ldc.i4.3",
                "stsfld System.Int32 C::A",
                "ret");
            var handler = Assert.Single(woven.Body.ExceptionHandlers);
            Assert.Equal(5, woven.Body.Instructions.IndexOf(handler.TryStart));
            Assert.Equal(10, woven.Body.Instructions.IndexOf(handler.HandlerStart));
            Assert.Equal(15, woven.Body.Instructions.IndexOf(handler.HandlerEnd));
        }
    }

    [Fact]
    public void ToString_lists_instructions_with_CRLF_like_the_legacy_hash_input()
    {
        using var method = WeaverTestMethod.Build((il, _) =>
        {
            il.Emit(OpCodes.Ldstr, "a\nb");
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ret);
        });

        Assert.Equal("IL_0000: ldstr \"a\\nb\"\r\nIL_0005: pop\r\nIL_0006: ret\r\n", method.Weaver().ToString());
    }
}
