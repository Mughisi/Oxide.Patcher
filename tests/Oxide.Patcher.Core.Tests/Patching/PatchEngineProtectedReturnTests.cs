using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Patching;

/// <summary>
/// A return a hook leaves in a finally block cannot be moved out; the run counts it as a problem and says so.
/// </summary>
public sealed class PatchEngineProtectedReturnTests
{
    private const string _game = """
        public class Holder
        {
            public int Counter;
            public int Guarded(int x) { try { Counter = x; } finally { Counter = 0; } return x; }
        }
        """;

    private const string _gameDll = "Game.dll";

    [Fact]
    public async Task A_return_a_hook_leaves_in_a_finally_block_is_reported_as_a_problem_with_the_method_named_and_the_hook_still_applies()
    {
        var store = PatchEngineFixture.Store((_gameDll, _game));
        var method = store.Assembly(_gameDll).MainModule.GetType("Holder").Methods.Single(m => m.Name == "Guarded");
        // Past the first instruction of the finally block, so in the middle of it.
        var insideFinally = method.Body.Instructions.IndexOf(Assert.Single(method.Body.ExceptionHandlers).HandlerStart) + 1;
        var guarded = Signature("Guarded", returnType: "System.Int32", parameters: "System.Int32");
        var hook = Modify(_gameDll, "Holder", guarded, "ReturnFromFinally", insideFinally, [new InstructionData("ldc_i4_0", OpType.None, null, false), new InstructionData("ret", OpType.None, null, false)]);

        var report = await Run(Engine(), Project(Manifest(_gameDll, [hook])), store);

        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks).Outcome);
        var diagnostic = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.UnmovableProtectedReturn);
        Assert.Equal(Severity.Error, diagnostic.Severity);
        Assert.Contains("Holder::Guarded", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(_gameDll, diagnostic.Assembly);
        Assert.Equal(1, report.Problems);
    }

    [Fact]
    public async Task A_return_in_a_try_block_is_moved_out_and_is_not_a_problem()
    {
        var store = PatchEngineFixture.Store((_gameDll, _game));
        var method = store.Assembly(_gameDll).MainModule.GetType("Holder").Methods.Single(m => m.Name == "Guarded");
        // The last instruction of the try block (its `leave`): code inserted there is inside the block.
        var insideTry = method.Body.Instructions.IndexOf(Assert.Single(method.Body.ExceptionHandlers).TryEnd) - 1;
        var guarded = Signature("Guarded", returnType: "System.Int32", parameters: "System.Int32");
        var hook = Modify(_gameDll, "Holder", guarded, "ReturnFromTry", insideTry, [new InstructionData("ldc_i4_0", OpType.None, null, false), new InstructionData("ret", OpType.None, null, false)]);
        // The control: without the relocation the hook's `ret` really lies inside the try block.
        Assert.True(ReturnsInsideTry(HookHarness.Run(_game, "Holder", "Guarded", [hook], leaveProtectedRegions: false).Method));

        var report = await Run(Engine(), Project(Manifest(_gameDll, [hook])), store);

        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks).Outcome);
        Assert.DoesNotContain(report.Diagnostics, d => d.Code == DiagnosticCodes.UnmovableProtectedReturn);
        Assert.Equal(0, report.Problems);
        var patched = store.Assembly(_gameDll).MainModule.GetType("Holder").Methods.Single(m => m.Name == "Guarded");
        Assert.False(ReturnsInsideTry(patched), IlAssert.Dump(patched));
        Assert.Contains(patched.Body.Instructions, i => i.OpCode == OpCodes.Ret);
    }

    [Fact]
    public async Task A_return_in_a_try_block_is_moved_out_when_the_assembly_references_mscorlib()
    {
        var mscorlib = PatchEngineFixture.StoreAgainstMscorlib((_gameDll, _game));
        var runtime = PatchEngineFixture.Store((_gameDll, _game));
        Assert.DoesNotContain(mscorlib.Assembly(_gameDll).MainModule.AssemblyReferences, r => r.Name == "System.Runtime");
        Assert.Contains(mscorlib.Assembly(_gameDll).MainModule.AssemblyReferences, r => r.Name == "mscorlib");
        var guarded = Signature("Guarded", returnType: "System.Int32", parameters: "System.Int32");

        var report = await Run(Engine(), Project(Manifest(_gameDll, [InsideTry(mscorlib, guarded)])), mscorlib);
        var control = await Run(Engine(), Project(Manifest(_gameDll, [InsideTry(runtime, guarded)])), runtime);

        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks).Outcome);
        Assert.DoesNotContain(report.Diagnostics, d => d.Code == DiagnosticCodes.UnmovableProtectedReturn);
        Assert.Equal(0, report.Problems);
        var patched = mscorlib.Assembly(_gameDll).MainModule.GetType("Holder").Methods.Single(m => m.Name == "Guarded");
        Assert.False(ReturnsInsideTry(patched), IlAssert.Dump(patched));
        Assert.Contains(patched.Body.Instructions, i => i.OpCode == OpCodes.Ret);
        Assert.Equal(0, control.Problems);
        Assert.Equal(Lines(runtime, _gameDll, "Holder", "Guarded"), Lines(mscorlib, _gameDll, "Holder", "Guarded"));
    }

    [Fact]
    public async Task An_unmovable_return_in_an_mscorlib_assembly_still_fails_with_OXP3027()
    {
        var store = PatchEngineFixture.StoreAgainstMscorlib((_gameDll, _game));
        var method = store.Assembly(_gameDll).MainModule.GetType("Holder").Methods.Single(m => m.Name == "Guarded");
        var insideFinally = method.Body.Instructions.IndexOf(Assert.Single(method.Body.ExceptionHandlers).HandlerStart) + 1;
        var guarded = Signature("Guarded", returnType: "System.Int32", parameters: "System.Int32");
        var hook = Modify(_gameDll, "Holder", guarded, "ReturnFromFinally", insideFinally, [new InstructionData("ldc_i4_0", OpType.None, null, false), new InstructionData("ret", OpType.None, null, false)]);

        var report = await Run(Engine(), Project(Manifest(_gameDll, [hook])), store);

        var diagnostic = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.UnmovableProtectedReturn);
        Assert.Equal(Severity.Error, diagnostic.Severity);
        Assert.Contains("Holder::Guarded", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(1, report.Problems);
    }

    /// <summary>
    /// A hook that returns from the last instruction of the try block of <c>Holder::Guarded</c> in <paramref name="store"/>.
    /// </summary>
    private static ModifyHook InsideTry(EngineStore store, MethodSignature guarded)
    {
        var method = store.Assembly(_gameDll).MainModule.GetType("Holder").Methods.Single(m => m.Name == "Guarded");
        var insideTry = method.Body.Instructions.IndexOf(Assert.Single(method.Body.ExceptionHandlers).TryEnd) - 1;

        return Modify(_gameDll, "Holder", guarded, "ReturnFromTry", insideTry, [new InstructionData("ldc_i4_0", OpType.None, null, false), new InstructionData("ret", OpType.None, null, false)]);
    }

    /// <summary>
    /// Whether a <c>ret</c> lies inside any try block of the method (the end of a block is exclusive).
    /// </summary>
    private static bool ReturnsInsideTry(MethodDefinition method)
    {
        var instructions = method.Body.Instructions;

        return method.Body.ExceptionHandlers.Any(handler =>
        {
            var start = instructions.IndexOf(handler.TryStart);
            var end = handler.TryEnd is null ? instructions.Count : instructions.IndexOf(handler.TryEnd);

            return Enumerable.Range(start, end - start).Any(i => instructions[i].OpCode == OpCodes.Ret);
        });
    }
}
