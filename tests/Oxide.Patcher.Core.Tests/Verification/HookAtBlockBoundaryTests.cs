using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Verification;

/// <summary>
/// Hooks at the edges of try, catch, filter, finally and fault blocks: patched by the engine, then run on .NET and, when <c>OXIDE_TEST_MONO</c> is
/// set, on Mono. The last test compares every position of every method with what the legacy tool writes there: the output may differ only where the
/// legacy output cannot run or runs a finally block early.
/// </summary>
public sealed class HookAtBlockBoundaryTests
{
    private static readonly BlockCase _finally = new("Finally", "Use(10); try { Use(11); } finally { Use(14); } Use(15);");
    private static readonly BlockCase _catch = new("Catch", "Use(10); try { Use(11); if (a == 1) { throw new Exception(); } Use(12); } catch (Exception) { Use(13); } Use(15);");
    private static readonly BlockCase _twoCatches = new("TwoCatches", "try { Use(11); if (a == 1) { throw new InvalidOperationException(); } if (a == 2) { throw new Exception(); } } catch (InvalidOperationException) { Use(12); } catch (Exception) { Use(13); } Use(15);");
    private static readonly BlockCase _filter = new("Filter", "try { Use(11); if (a == 1) { throw new InvalidOperationException(\"x\"); } if (a == 2) { throw new InvalidOperationException(\"y\"); } } catch (InvalidOperationException e) when (e.Message == \"x\") { Use(12); } catch (Exception) { Use(13); } Use(15);");
    private static readonly BlockCase _loop = new("LoopInTry", "try { do { Use(11); a--; } while (a > 0); } catch (Exception) { Use(12); } Use(15);");
    private static readonly BlockCase _loopFinally = new("LoopInTryFinally", "try { do { Use(11); a--; } while (a > 0); } finally { Use(12); } Use(15);");
    private static readonly BlockCase _leave = new("LeaveToTry", "try { x: Use(11); try { if (a-- > 0) { goto x; } } finally { Use(12); } } finally { Use(13); } Use(15);");
    private static readonly BlockCase _leaveCatch = new("LeaveToTryCatch", "try { x: Use(11); try { if (a-- > 0) { goto x; } } finally { Use(12); } } catch (Exception) { Use(13); } Use(15);");
    private static readonly BlockCase _leaveNested = new("LeaveToNestedTries", "try { try { x: Use(11); try { if (a-- > 0) { goto x; } } finally { Use(12); } } catch (Exception) { Use(13); } } finally { Use(14); } Use(15);");
    private static readonly BlockCase _catchFinally = new("CatchFinally", "try { Use(11); if (a == 1) { throw new Exception(); } } catch (Exception) { Use(13); } finally { Use(14); } Use(15);");
    private static readonly BlockCase _throwInCatch = new("ThrowInCatch", "try { Use(11); if (a == 1) { throw new Exception(); } } catch (Exception) { try { Use(12); throw new InvalidOperationException(); } finally { Use(13); } } Use(15);");
    private static readonly BlockCase _tryInFinally = new("TryInFinally", "try { Use(11); } finally { try { Use(12); } finally { Use(13); } Use(14); } Use(15);");
    private static readonly BlockCase _catchThenTry = new("CatchThenTry", "try { Use(11); if (a == 1) { throw new Exception(); } } catch (Exception) { Use(12); } try { Use(13); } finally { Use(14); } Use(15);");
    private static readonly BlockCase _fault = new(BlockGame.Fault, "try { Use(11); if (a == 1) { throw new Exception(); } } finally { Use(14); } Use(15);");
    private static readonly BlockCase _leaveFault = new(BlockGame.LeaveToFault, _leave.Code);
    private static readonly BlockCase _apart = new(BlockGame.Apart, "try { Use(11); if (a == 1) { throw new Exception(); } } catch (Exception) { Use(13); } Use(15);");
    private static readonly BlockCase _switchInTry = new("SwitchInTry", "try { switch (a) { case 0: Use(20); break; case 1: Use(21); break; case 2: Use(22); break; } } catch (Exception) { Use(12); } Use(15);");
    private static readonly BlockCase _retry = new("Retry", "retry: try { Use(11); if (a-- > 0) { throw new Exception(); } } catch (Exception) { Use(12); goto retry; } Use(15);");

    private static readonly BlockCase[] _cases =
        [_finally, _catch, _twoCatches, _filter, _loop, _loopFinally, _leave, _leaveCatch, _leaveNested, _catchFinally, _throwInCatch, _tryInFinally, _catchThenTry, _fault, _leaveFault, _apart, _switchInTry, _retry];

    /// <summary>
    /// A hook at one edge and what the method must log for the argument.
    /// </summary>
    /// <param name="Case">The method.</param>
    /// <param name="Name">The name of the edge, unique for the method.</param>
    /// <param name="At">Finds the instruction.</param>
    /// <param name="Argument">The argument.</param>
    /// <param name="Plain">The log without a hook.</param>
    /// <param name="Go">The log with a hook that lets the method go on.</param>
    /// <param name="Stop">The log with a hook that makes the method return; null where nothing can return.</param>
    private sealed record Edge(BlockCase Case, string Name, Func<MethodBody, Instruction> At, int Argument, string Plain, string Go, string? Stop)
    {
        public string Method => Case.Name + Name;
    }

    private static ExceptionHandler First(MethodBody body) => body.ExceptionHandlers[0];

    private static ExceptionHandler Last(MethodBody body) => body.ExceptionHandlers[^1];

    private static readonly Edge[] _edges =
    [
        new(_finally, "HandlerStart", b => First(b).HandlerStart, 0, "10 11 14 15", "10 11 H 14 15", null),
        new(_finally, "HandlerEnd", b => First(b).HandlerEnd, 0, "10 11 14 15", "10 11 14 H 15", "10 11 14 H"),
        new(_finally, "TryStart", b => First(b).TryStart, 0, "10 11 14 15", "10 H 11 14 15", "10 H"),
        new(_catch, "HandlerEnd", b => First(b).HandlerEnd, 0, "10 11 12 15", "10 11 12 H 15", "10 11 12 H"),
        new(_catch, "HandlerEndAfterThrow", b => First(b).HandlerEnd, 1, "10 11 13 15", "10 11 13 H 15", "10 11 13 H"),
        new(_catch, "HandlerStart", b => First(b).HandlerStart, 1, "10 11 13 15", "10 11 H 13 15", "10 11 H"),
        new(_twoCatches, "SecondHandlerStart", b => Last(b).HandlerStart, 2, "11 13 15", "11 H 13 15", "11 H"),
        new(_twoCatches, "SecondHandlerStartOther", b => Last(b).HandlerStart, 1, "11 12 15", "11 12 15", "11 12 15"),
        new(_filter, "FilterStart", b => First(b).FilterStart, 1, "11 12 15", "11 H 12 15", null),
        new(_filter, "FilterStartRejects", b => First(b).FilterStart, 2, "11 13 15", "11 H 13 15", null),
        new(_filter, "FilterHandlerStart", b => First(b).HandlerStart, 1, "11 12 15", "11 H 12 15", "11 H"),
        new(_loop, "TryStart", b => First(b).TryStart, 2, "11 11 15", "H 11 H 11 15", "H"),
        new(_loopFinally, "TryStart", b => First(b).TryStart, 2, "11 11 12 15", "H 11 H 11 12 15", "H 12"),
        new(_leave, "TryStart", b => Last(b).TryStart, 1, "11 12 11 12 13 15", "H 11 12 H 11 12 13 15", "H 13"),
        new(_leaveCatch, "TryStart", b => Last(b).TryStart, 1, "11 12 11 12 15", "H 11 12 H 11 12 15", "H"),
        new(_leaveNested, "TryStart", b => Last(b).TryStart, 1, "11 12 11 12 14 15", "H 11 12 H 11 12 14 15", "H 14"),
        new(_catchFinally, "HandlerStart", b => Last(b).HandlerStart, 0, "11 14 15", "11 H 14 15", null),
        new(_catchFinally, "HandlerStartAfterThrow", b => Last(b).HandlerStart, 1, "11 13 14 15", "11 13 H 14 15", null),
        new(_throwInCatch, "HandlerEnd", b => Last(b).HandlerEnd, 0, "11 15", "11 H 15", "11 H"),
        new(_tryInFinally, "HandlerStart", b => Last(b).HandlerStart, 0, "11 12 13 14 15", "11 H 12 13 14 15", null),
        new(_catchThenTry, "HandlerEnd", b => First(b).HandlerEnd, 0, "11 13 14 15", "11 H 13 14 15", "11 H"),
        new(_fault, "HandlerStart", b => First(b).HandlerStart, 1, "11 14 Exception", "11 H 14 Exception", null),
        new(_fault, "HandlerStartNotRun", b => First(b).HandlerStart, 0, "11 15", "11 15", null),
        new(_apart, "TryEnd", b => First(b).TryEnd, 0, "11 15", "11 H 15", "11 H"),
        new(_apart, "TryEndAfterThrow", b => First(b).TryEnd, 1, "11 13 15", "11 13 H 15", "11 13 H"),
        new(_retry, "TryStart", b => First(b).TryStart, 1, "11 12 11 15", "H 11 12 H 11 15", "H"),
    ];

    private static InstructionData Ins(string opCode, OpType type = OpType.None, object? operand = null) => new(opCode, type, operand, false);

    private static MethodSignature SignatureOf(string method, bool value) => Signature(method, returnType: value ? "System.Int32" : "System.Void", parameters: "System.Int32");

    private static SimpleHook SimpleAt(string method, int index, ReturnBehavior behavior = ReturnBehavior.ExitWhenValidType) =>
        Simple(BlockGame.File, BlockGame.Type, SignatureOf(method, true), method, index, returnBehavior: behavior);

    private static ModifyHook ModifyAt(string method, int index, bool returns) =>
        Modify(BlockGame.File, BlockGame.Type, SignatureOf(method, false), method, index,
            returns ? [Ins("call", OpType.Method, "HookLog|HookLog|Hit()"), Ins("brfalse_s", OpType.Instruction, index), Ins("ret")] : [Ins("call", OpType.Method, "HookLog|HookLog|Hit()"), Ins("pop")]);

    private static EngineStore Folder((byte[] Game, byte[] Core, byte[] Log) images, byte[]? mscorlib = null)
    {
        var store = new EngineStore();
        store.Seed(mscorlib is null ? "System.Runtime.dll" : "mscorlib.dll", mscorlib ?? File.ReadAllBytes(Path.Combine(ReferenceDirectory(), "System.Runtime.dll")));
        store.Seed("Oxide.Core.dll", images.Core);
        store.Seed("HookLog.dll", images.Log);
        store.Seed(BlockGame.File, images.Game);

        return store;
    }

    private static Dictionary<string, MethodDefinition> Methods(AssemblyDefinition assembly) =>
        assembly.MainModule.GetType(BlockGame.Type).Methods.ToDictionary(m => m.Name, StringComparer.Ordinal);

    private static BlockCase Case(string name) => _cases.Single(c => c.Name == name);

    /// <summary>
    /// One method per edge and hook kind, all in one assembly, patched in one verified run.
    /// </summary>
    private static async Task<(EngineStore Store, (byte[] Game, byte[] Core, byte[] Log) Images)> PatchEdgesAsync(byte[]? mscorlib)
    {
        var images = BlockGame.Compile(
            _edges.SelectMany(e => new[] { (e.Method + "Plain", false, e.Case), (e.Method + "Simple", true, e.Case), (e.Method + "Modify", false, e.Case) }), mscorlib);
        var store = Folder(images, mscorlib);
        var methods = Methods(store.Assembly(BlockGame.File));
        var hooks = new List<HookDefinition>();
        foreach (var edge in _edges)
        {
            int IndexIn(string method) => methods[method].Body.Instructions.IndexOf(edge.At(methods[method].Body));
            hooks.Add(SimpleAt(edge.Method + "Simple", IndexIn(edge.Method + "Simple"), edge.Stop is null ? ReturnBehavior.Continue : ReturnBehavior.ExitWhenValidType));
            hooks.Add(ModifyAt(edge.Method + "Modify", IndexIn(edge.Method + "Modify"), edge.Stop is not null));
        }

        var report = await Run(Engine(), Project(Manifest(BlockGame.File, hooks)), store, new PatchOptions(Verify: true));

        Assert.Empty(report.Hooks.Where(h => h.Outcome != HookOutcome.Applied).Select(h => $"{h.Name}: {h.Reason}"));
        Assert.Empty(report.Diagnostics.Select(d => d.Message));

        return (store, images);
    }

    private static void AssertLogs(Dictionary<string, string> logs)
    {
        var wrong = new List<string>();
        void Check(string run, string expected)
        {
            if (logs[run] != expected)
            {
                wrong.Add($"{run}: expected '{expected}', logged '{logs[run]}'");
            }
        }

        foreach (var edge in _edges)
        {
            static string With(string log, int result) => log.EndsWith("Exception", StringComparison.Ordinal) ? log : $"{log} ={result}";
            Check($"{edge.Method}Plain go {edge.Argument}", edge.Plain);
            Check($"{edge.Method}Simple go {edge.Argument}", With(edge.Go, 7));
            Check($"{edge.Method}Modify go {edge.Argument}", edge.Go);
            if (edge.Stop is { } stop)
            {
                Check($"{edge.Method}Simple stop {edge.Argument}", With(stop, stop.Contains('H', StringComparison.Ordinal) ? 99 : 7));
                Check($"{edge.Method}Modify stop {edge.Argument}", stop);
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public async Task A_hook_at_the_edge_of_a_block_runs_right_before_the_instruction_and_can_return_on_NET()
    {
        var (store, images) = await PatchEdgesAsync(null);

        AssertLogs(BlockGame.Run(store.Read(BlockGame.File), images.Core, images.Log));
    }

    [Fact]
    public async Task A_hook_at_the_edge_of_a_block_runs_right_before_the_instruction_and_can_return_on_Mono_when_OXIDE_TEST_MONO_is_set()
    {
        var mono = MonoRuntime.FromEnvironment();
        var mscorlib = File.ReadAllBytes(mono.Mscorlib);
        var (store, images) = await PatchEdgesAsync(mscorlib);
        using var folder = new TempDirectory();
        File.WriteAllBytes(Path.Combine(folder.Path, BlockGame.File), store.Read(BlockGame.File));
        File.WriteAllBytes(Path.Combine(folder.Path, "Oxide.Core.dll"), images.Core);
        File.WriteAllBytes(Path.Combine(folder.Path, "HookLog.dll"), images.Log);
        File.WriteAllBytes(Path.Combine(folder.Path, "Runner.exe"), BlockGame.Runner(store.Read(BlockGame.File), images.Log, mscorlib));

        var (exitCode, output, errors) = await mono.RunAsync(Path.Combine(folder.Path, "Runner.exe"), TestContext.Current.CancellationToken);

        Assert.True(exitCode == 0, $"Mono exited with {exitCode}: {errors}");
        AssertLogs(BlockGame.Parse(output));
    }

    // ---- returns that cannot be made ----

    [Theory]
    [InlineData("Finally", "finally")]
    [InlineData("Filter", "filter")]
    [InlineData("Fault", "fault")]
    public async Task A_hook_that_returns_at_the_start_of_a_block_nothing_may_return_from_is_named_with_the_way_out(string name, string block)
    {
        var images = BlockGame.Compile([("M", true, Case(name))]);
        var store = Folder(images);
        var body = Methods(store.Assembly(BlockGame.File))["M"].Body;
        var project = Project(Manifest(BlockGame.File, [SimpleAt("M", body.Instructions.IndexOf(First(body).FilterStart ?? First(body).HandlerStart))]));

        var report = await Run(Engine(), project, store);

        var diagnostic = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.UnmovableProtectedReturn);
        Assert.Equal(Severity.Error, diagnostic.Severity);
        Assert.Contains("Hook 'M'", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains($"inside a {block} block of Game::M", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("Continue", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(report.Hooks[0].Id, diagnostic.Hook);
        Assert.Equal(1, report.Problems);

        // With verification the method keeps its code.
        var verified = await Run(Engine(), project, Folder(images), new PatchOptions(Verify: true));
        Assert.Equal(HookOutcome.Failed, Assert.Single(verified.Hooks).Outcome);
    }

    // ---- positions no edge can be moved for ----

    [Fact]
    public async Task When_no_placement_works_a_warning_says_that_the_method_cannot_run()
    {
        // The switch enters the try block at its first statement, the loop in the block at the hook: only one of them can be the start of the block.
        const string Code = "switch (a) { case 0: Use(20); break; case 1: try { do { Use(11); a--; } while (a > 0); } catch (Exception) { Use(12); } break; case 2: Use(22); break; case 3: Use(23); break; } Use(15);";

        var (warnings, logs) = await WarningsAtTryStart(new BlockCase("M", Code), index => SimpleAt("M", index, ReturnBehavior.Continue));

        Assert.Contains(warnings, w => w.Contains("Hook 'M'", StringComparison.Ordinal) && w.Contains(".NET cannot run the patched method", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("a switch case jumps to", StringComparison.Ordinal));
        Assert.Contains(nameof(InvalidProgramException), logs["M go 1"], StringComparison.Ordinal);
    }

    // Put back, the jumps that go past the catch block are pointed at the hook inside it, as the legacy tool does.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Modify_hook_that_replaces_the_jump_at_the_end_of_a_catch_block_is_warned_about(bool putBack)
    {
        var images = BlockGame.Compile([("M", true, _catch)]);
        var store = Folder(images);
        var body = Methods(store.Assembly(BlockGame.File))["M"].Body;
        var last = body.Instructions.IndexOf(First(body).HandlerEnd) - 1;
        InstructionData[] code = [Ins("call", OpType.Method, "HookLog|HookLog|Hit()"), Ins("pop")];
        var hook = Modify(BlockGame.File, BlockGame.Type, SignatureOf("M", true), "M", last, putBack ? [.. code, Ins("leave", OpType.Instruction, last + 1)] : code) with { RemoveCount = 1 };

        var report = await Run(Engine(), Project(Manifest(BlockGame.File, [hook])), store);

        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks).Outcome);
        var warning = Assert.Single(report.Diagnostics);
        Assert.Equal((DiagnosticCodes.InjectionAtJumpTarget, Severity.Warning, report.Hooks[0].Id), (warning.Code, warning.Severity, warning.Hook));
        Assert.Contains(".NET cannot run the patched method", warning.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(InvalidProgramException), BlockGame.Run(store.Read(BlockGame.File), images.Core, images.Log)["M go 0"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task When_a_finally_block_still_runs_early_the_warning_says_that_and_not_that_the_method_cannot_run()
    {
        var code = "switch (a) { case 0: Use(20); break; case 1: " + _leave.Code.Replace("Use(15);", "break;", StringComparison.Ordinal) + " case 2: Use(22); break; case 3: Use(23); break; } Use(15);";

        var (warnings, logs) = await WarningsAtTryStart(new BlockCase("M", code), index => SimpleAt("M", index, ReturnBehavior.Continue));

        Assert.Contains(warnings, w => w.Contains("Hook 'M'", StringComparison.Ordinal) && w.Contains("finally block runs too early", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, w => w.Contains("cannot run", StringComparison.Ordinal));
        Assert.Equal("11 12 13 H 11 12 13 15 =7", logs["M go 1"]);
    }

    /// <summary>
    /// Hooks the start of the try block that lies last in the handler table, with verification off. The compiler puts a <c>nop</c> between a switch and a
    /// try block; here the switch jumps to the block itself, as other compilers and obfuscators may write it.
    /// </summary>
    private static async Task<(List<string> Warnings, Dictionary<string, string> Logs)> WarningsAtTryStart(BlockCase block, Func<int, HookDefinition> hook)
    {
        var images = BlockGame.Compile([("M", true, block)]);
        using var game = AssemblyDefinition.ReadAssembly(new MemoryStream(images.Game));
        var body = Methods(game)["M"].Body;
        var table = body.Instructions.Select(i => i.Operand).OfType<Instruction[]>().Single();
        var entry = Array.IndexOf(table, Last(body).TryStart.Previous);
        table[entry] = Last(body).TryStart;
        using var written = new MemoryStream();
        game.Write(written);
        var store = Folder((written.ToArray(), images.Core, images.Log));

        var report = await Run(Engine(), Project(Manifest(BlockGame.File, [hook(body.Instructions.IndexOf(Last(body).TryStart))])), store);

        Assert.All(report.Diagnostics, d => Assert.Equal((DiagnosticCodes.InjectionAtJumpTarget, Severity.Warning), (d.Code, d.Severity)));

        return ([.. report.Diagnostics.Select(d => d.Message)], BlockGame.Run(store.Read(BlockGame.File), images.Core, images.Log));
    }

    // ---- several hooks at one edge ----

    [Theory]
    [InlineData("Finally", "10 11 H H 14 15 =7")]
    [InlineData("Catch", "10 11 12 H H 15 =7")]
    [InlineData("LoopInTry", "H H 11 15 =7")]
    [InlineData("LeaveToTry", "H H 11 12 13 15 =7")]
    public async Task Several_hooks_at_one_edge_all_run_in_front_of_it(string name, string expected)
    {
        var images = BlockGame.Compile([("M", true, Case(name))]);
        foreach (var indexBase in new[] { IndexBase.Original, IndexBase.Modified })
        {
            var store = Folder(images);
            var body = Methods(store.Assembly(BlockGame.File))["M"].Body;
            var index = body.Instructions.IndexOf(name switch { "Finally" => First(body).HandlerStart, "Catch" => First(body).HandlerEnd, _ => Last(body).TryStart });
            var hooks = Enumerable.Range(0, 2).Select(i => Simple(BlockGame.File, BlockGame.Type, SignatureOf("M", true), "Hook" + i, index, order: i) with { IndexBase = indexBase });

            var report = await Run(Engine(), Project(Manifest(BlockGame.File, hooks)), store, new PatchOptions(Verify: true));

            Assert.Equal(0, report.Problems);
            Assert.Equal(expected, BlockGame.Run(store.Read(BlockGame.File), images.Core, images.Log)["M go 0"]);
        }
    }

    // ---- every position against the legacy tool ----

    /// <summary>
    /// The hooks tried at every position.
    /// </summary>
    public enum Kind
    {
        /// <summary>
        /// A Simple hook that lets the method go on.
        /// </summary>
        Continue,

        /// <summary>
        /// A Simple hook that can make it return.
        /// </summary>
        Exit,

        /// <summary>
        /// A Modify hook that does nothing but return, so control never runs from it into the method.
        /// </summary>
        Return
    }

    [Theory]
    [InlineData(Kind.Continue)]
    [InlineData(Kind.Exit)]
    [InlineData(Kind.Return)]
    public async Task The_output_differs_from_the_legacy_tools_only_where_that_cannot_run_or_runs_a_finally_early(Kind kind)
    {
        var (legacy, why) = LegacySimple.Instance;
        Assert.True(legacy is not null, why);
        var plain = _cases.Select(c => (c.Name, true, c)).ToArray();
        using var measured = AssemblyDefinition.ReadAssembly(new MemoryStream(BlockGame.Compile(plain).Game));
        var lengths = Methods(measured);
        var positions = _cases.SelectMany(c => lengths[c.Name].Body.Instructions.Select((_, i) => (Name: $"{c.Name}_{i}", Case: c, Index: i))).ToList();
        var images = BlockGame.Compile([.. positions.Select(p => (p.Name, true, p.Case)), .. plain]);
        HookDefinition HookFor(string name, int index) => kind switch
        {
            Kind.Continue => SimpleAt(name, index, ReturnBehavior.Continue),
            Kind.Exit => SimpleAt(name, index),
            _ => Modify(BlockGame.File, BlockGame.Type, SignatureOf(name, true), name, index, [Ins("ldc_i4_s", OpType.SByte, "99"), Ins("ret")])
        };

        var store = Folder(images);
        var report = await Run(Engine(), Project(Manifest(BlockGame.File, positions.Select(p => HookFor(p.Name, p.Index)))), store);
        Assert.All(report.Hooks, h => Assert.Equal(HookOutcome.Applied, h.Outcome));

        // The legacy tool, with the relocation of returns it also ran on assemblies like this one.
        var untouched = Folder(images);
        using var oxide = untouched.Assembly("Oxide.Core.dll");
        using var folder = new TempDirectory();
        File.WriteAllBytes(Path.Combine(folder.Path, "System.Runtime.dll"), untouched.Read("System.Runtime.dll"));
        var game = new AssemblyLoader(untouched, new DiagnosticList()).LoadOriginal(BlockGame.File, null)!;
        var legacyMethods = Methods(game);
        foreach (var (name, _, index) in positions)
        {
            var run = legacy.Apply(HookFor(name, index), oxide, folder.Path, legacyMethods[name], writeBack: true);
            Assert.True(run.Applied, $"{name}: {run.Problem}");
            ProtectedRegions.LeaveProtectedRegionsBeforeReturning(legacyMethods[name], out _);
        }

        using var written = new MemoryStream();
        game.Write(written);
        var before = BlockGame.Run(written.ToArray(), images.Core, images.Log);
        var after = BlockGame.Run(store.Read(BlockGame.File), images.Core, images.Log);
        using var theirAssembly = AssemblyDefinition.ReadAssembly(new MemoryStream(written.ToArray()));
        var theirs = Methods(theirAssembly);
        var ours = Methods(store.Assembly(BlockGame.File));

        string[] goes = [" go 0", " go 1", " go 2"];
        string[] all = [.. goes, " stop 0", " stop 1", " stop 2"];
        var changed = new List<string>();
        var wrong = new List<string>();
        foreach (var (name, block, _) in positions)
        {
            bool CannotRun(Dictionary<string, string> logs) => all.Any(r => logs[name + r].Contains(nameof(InvalidProgramException), StringComparison.Ordinal));
            // While the hook lets the method go on, the method must do exactly what it did.
            bool Alters(Dictionary<string, string> logs) => kind != Kind.Return && goes.Any(r => WithoutHook(logs[name + r]) != before[block.Name + r]);
            string Logs(Dictionary<string, string> logs) => string.Join(" | ", all.Select(r => logs[name + r]));
            if ((kind == Kind.Continue && CannotRun(after)) || (Alters(after) && !CannotRun(after)))
            {
                wrong.Add($"{name} does not work: {Logs(after)}");
            }

            var (mine, legacyIl) = (IlAssert.DumpFull(ours[name]), IlAssert.DumpFull(theirs[name]));
            if (mine != legacyIl)
            {
                changed.Add(name);
                if (!CannotRun(before) && !Alters(before))
                {
                    wrong.Add($"{name} differs from a legacy output that works: {Logs(before)} became {Logs(after)}\n{legacyIl}\n->\n{mine}");
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{positions.Count} positions, {changed.Count} changed: {string.Join(", ", changed)}");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        Assert.NotEmpty(changed);
    }

    private static string WithoutHook(string log) => string.Join(' ', log.Split(' ').Where(w => w != "H"));
}
