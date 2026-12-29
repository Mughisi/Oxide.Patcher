using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Patching;

/// <summary>
/// Runs identical seeded operation scripts on the legacy weaver (compiled from the repository's legacy source) and the
/// new one, and compares the listings and handler boundaries after every operation and after <c>Apply</c>.
/// </summary>
/// <remarks>
/// Known deviations are not compared: a script stops when the legacy weaver throws or leaves a branch to a removed instruction; scripts do not use the enumerator,
/// indexes above 255 or <c>Stloc_n</c>/<c>Ldloc_n</c>. After <c>Apply</c> the new body may differ only by having long forms of short branches legacy left out of range.
/// </remarks>
[SuppressMessage("Security", "CA5394", Justification = "Seeded randomness generates reproducible test scripts.")]
public sealed class LegacyWeaverDifferentialTests
{
    private const int _opsPerScript = 12;

    private const string _corpus = """
        public class D
        {
            public static int Field;
            public static int Loop(int n) { int s = 0; for (int i = 0; i < n; i++) { if (i % 3 == 0) continue; s += i; } return s; }
            public static int Switch(int x) { switch (x) { case 0: return 1; case 1: return 5; case 2: return 7; case 5: return 9; default: return -1; } }
            public static int TryAll(int x, object o)
            {
                try { if (x > 3) return 1; x += o.GetHashCode(); }
                catch (System.InvalidOperationException) when (x > 5) { x = 1; }
                catch { return 2; }
                finally { Field++; }
                return x;
            }
            public static void Nested(int x) { try { try { Field = x; } finally { Field++; } } catch { Field = 0; } while (Field < x) Field += 2; }
            public static int Early(int x) { if (x == 0) return 0; if (x == 1) return 10; Field = x; return x * 2; }
            public static string Text(string s) { foreach (var c in s) { if (c == 'a') return "a"; } return s; }
        }
        """;

    private static readonly Lazy<byte[]> _corpusBytes = new(() => CorpusCompiler.Compile(_corpus, "Differential"));

    private static readonly OpCode[] _shortBranches = [OpCodes.Br_S, OpCodes.Brtrue_S, OpCodes.Brfalse_S, OpCodes.Leave_S, OpCodes.Beq_S];

    private static Type LegacyType()
    {
        var (type, why) = LegacyWeaver.Type;
        Assert.SkipWhen(type is null, "the legacy weaver source is not available: " + why);

        return type;
    }

    [Theory]
    [InlineData("Loop")]
    [InlineData("Switch")]
    [InlineData("TryAll")]
    [InlineData("Nested")]
    [InlineData("Early")]
    [InlineData("Text")]
    public void Seeded_scripts_on_corpus_methods_give_the_legacy_result(string methodName)
    {
        var legacy = LegacyType();
        var tally = new Tally();
        for (var seed = 0; seed < 60; seed++)
        {
            using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(_corpusBytes.Value));
            var method = assembly.MainModule.GetType("D").Methods.Single(m => m.Name == methodName);
            Compare(legacy, method, seed, tally);
        }

        Assert.True(tally.Compared >= 30, tally.ToString()); // 38 to 48 of 60 on this corpus; the rest stop at a documented deviation
    }

    [Fact]
    public void Seeded_scripts_on_a_sample_of_real_Rust_methods_give_the_legacy_result()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        Assert.SkipWhen(string.IsNullOrEmpty(managed), "OXIDE_TEST_RUST_MANAGED is not set");
        var legacy = LegacyType();
        using var assembly = new AssemblyLoader(new DiskAssemblyStore(managed), new DiagnosticList()).LoadOriginal("Assembly-CSharp.dll", null);
        Assert.NotNull(assembly);
        var candidates = assembly.MainModule.GetTypes()
            .SelectMany(t => t.Methods)
            .Where(m => m.HasBody && m.Body.Instructions.Count >= 4)
            .OrderBy(m => m.FullName, StringComparer.Ordinal)
            .ToArray();
        var random = new Random(20261218);
        var withHandlers = candidates.Where(m => m.Body.HasExceptionHandlers).OrderBy(_ => random.Next()).Take(150);
        var others = candidates.Where(m => !m.Body.HasExceptionHandlers).OrderBy(_ => random.Next()).Take(150);
        var sample = withHandlers.Concat(others).ToArray();

        var tally = new Tally();
        for (var i = 0; i < sample.Length; i++)
        {
            Compare(legacy, sample[i], i, tally);
        }

        Assert.Equal(300, sample.Length);
        Assert.True(tally.Compared >= 230, tally.ToString()); // 247 of 300 on the 2026-12 build
    }

    private static void Compare(Type legacyType, MethodDefinition method, int seed, Tally tally)
    {
        var body = method.Body;
        var legacy = WeaverDriver.Legacy(legacyType, body, method.Module);
        var current = WeaverDriver.New(body, method.Module);
        var random = new Random(seed);
        var script = new List<string>();
        string Failure(string what) =>
            $"{what} in {method.FullName}, seed {seed}\nscript:\n  {string.Join("\n  ", script)}\n" +
            $"legacy:\n{legacy.Listing()}{legacy.Handlers()}\nnew:\n{current.Listing()}{current.Handlers()}";

        for (var step = 0; step < _opsPerScript; step++)
        {
            var op = Generate(random, current);
            script.Add(op.ToString());
            string legacyResult;
            try
            {
                legacyResult = op.Run(legacy);
            }
            catch (Exception e) when (e is ArgumentException or NullReferenceException or InvalidCastException)
            {
                tally.LegacyThrew++;

                return;
            }

            if (legacy.HasDanglingTarget())
            {
                tally.LegacyDangling++;

                return;
            }

            var currentResult = op.Run(current);
            if (legacyResult != currentResult || legacy.Pointer != current.Pointer ||
                legacy.Listing() != current.Listing() || legacy.Handlers() != current.Handlers())
            {
                Assert.Fail(Failure($"divergence after op {step} ({legacyResult} / {currentResult}, pointer {legacy.Pointer} / {current.Pointer})"));
            }
        }

        current.Apply(body);
        var after = Shape.Of(body, method.Module);
        legacy.Apply(body);
        var expected = Shape.Of(body, method.Module);
        if (after.Listing == expected.Listing && after.Handlers == expected.Handlers)
        {
            tally.Identical++;

            return;
        }

        // The only allowed difference: the legacy body left a short branch out of range (invalid IL), and the new Apply
        // promoted it and every branch that promotion pushed out of range in turn. So the legacy body after exactly that
        // fixed-point pass must equal the new one, and it must differ from the raw legacy body only in opcodes short to long.
        Assert.True(expected.OutOfShortRange.Contains(true), Failure("Apply results differ although legacy left every short branch in range") +
            $"\nnew applied:\n{after.Listing}\nlegacy applied:\n{expected.Listing}");
        new ILWeaver(body, method.Module).Apply(body);
        var promoted = Shape.Of(body, method.Module);
        var onlyPromotions = promoted.OpCodes.Length == expected.OpCodes.Length &&
            promoted.Operands.SequenceEqual(expected.Operands) && promoted.Handlers == expected.Handlers &&
            Enumerable.Range(0, promoted.OpCodes.Length).All(i =>
                promoted.OpCodes[i] == expected.OpCodes[i] || promoted.OpCodes[i] == BranchForms.ToLong(expected.OpCodes[i]));
        Assert.True(onlyPromotions && promoted.Listing == after.Listing && promoted.Handlers == after.Handlers,
            Failure("Apply results differ by more than the promotion of out-of-range short branches") +
            $"\nnew applied:\n{after.Listing}\nlegacy applied:\n{expected.Listing}");
        tally.PromotedAtApply++;
    }

    private static Op Generate(Random random, WeaverDriver state)
    {
        var count = state.Instructions.Count;
        var roll = random.Next(100);
        if (roll < 35)
        {
            return new Inject(random.Next(count), Steps(random, count, random.Next(100) < 20 ? random.Next(20, 40) : random.Next(1, 7)));
        }

        if (roll < 45)
        {
            return new Modify(random.Next(count), random.Next(0, 3), Steps(random, count, random.Next(0, 5)));
        }

        if (roll < 60)
        {
            return new AddAfterOp(random.Next(-1, count), Steps(random, count, 1).Single(s => s.Kind is not StepKind.PlaceFresh));
        }

        if (roll < 75)
        {
            return new RemoveAfterOp(random.Next(count), random.Next(0, 4));
        }

        var branches = Enumerable.Range(0, count).Where(i => state.Instructions[i].Operand is Instruction).ToArray();

        return branches.Length == 0
            ? new RemoveAfterOp(random.Next(count), 0)
            : new Redirect(branches[random.Next(branches.Length)], random.Next(count));
    }

    private static List<Step> Steps(Random random, int count, int length)
    {
        var steps = new List<Step>();
        var freshPending = false;
        while (steps.Count < length)
        {
            var roll = random.Next(100);
            if (length == 1)
            {
                roll %= 80; // a single AddAfter step: no fresh-target pattern
            }

            steps.Add(roll switch
            {
                < 30 => new Step(StepKind.Nop, 0),
                < 55 => new Step(StepKind.LdcI4, random.Next()),
                < 65 => new Step(StepKind.Ldstr, 0),
                < 80 => new Step(StepKind.BranchTo, random.Next(count), random.Next(_shortBranches.Length)),
                < 90 when !freshPending => new Step(StepKind.BranchFresh, 0, random.Next(_shortBranches.Length)),
                < 90 => new Step(StepKind.PlaceFresh, 0),
                _ => new Step(StepKind.Nop, 0),
            });
            freshPending = steps[^1].Kind switch
            {
                StepKind.BranchFresh => true,
                StepKind.PlaceFresh => false,
                _ => freshPending,
            };
        }

        if (freshPending)
        {
            steps.Add(new Step(StepKind.PlaceFresh, 0));
        }

        return steps;
    }

    private enum StepKind
    {
        Nop,
        LdcI4,
        Ldstr,
        BranchTo,
        BranchFresh,
        PlaceFresh,
    }

    private readonly record struct Step(StepKind Kind, int Arg, int Branch = 0)
    {
        public Instruction Create(WeaverDriver weaver, ref Instruction? fresh)
        {
            switch (Kind)
            {
                case StepKind.LdcI4:
                    return Instruction.Create(OpCodes.Ldc_I4, Arg);
                case StepKind.Ldstr:
                    return Instruction.Create(OpCodes.Ldstr, "s");
                case StepKind.BranchTo:
                    return Instruction.Create(_shortBranches[Branch], weaver.Instructions[Arg % weaver.Instructions.Count]);
                case StepKind.BranchFresh:
                    fresh = Instruction.Create(OpCodes.Ldnull);

                    return Instruction.Create(_shortBranches[Branch], fresh);
                case StepKind.PlaceFresh:
                    var placed = fresh ?? Instruction.Create(OpCodes.Nop);
                    fresh = null;

                    return placed;
                default:
                    return Instruction.Create(OpCodes.Nop);
            }
        }

        public override string ToString() => Kind switch
        {
            StepKind.LdcI4 => "ldc.i4",
            StepKind.BranchTo => $"{_shortBranches[Branch].Name}->{Arg}",
            StepKind.BranchFresh => $"{_shortBranches[Branch].Name}->fresh",
            _ => Kind.ToString().ToLowerInvariant(),
        };
    }

    private abstract record Op
    {
        /// <summary>
        /// Runs the operation; the returned text is compared between the weavers.
        /// </summary>
        public abstract string Run(WeaverDriver weaver);

        /// <summary>
        /// Adds the steps at the pointer, then redirects referrers of <paramref name="existing"/> outside the injected range to the first one (legacy Simple and Modify).
        /// </summary>
        protected static string InjectAndRedirect(WeaverDriver weaver, int start, Instruction existing, IReadOnlyList<Step> steps)
        {
            Instruction? fresh = null;
            Instruction? first = null;
            foreach (var step in steps)
            {
                var added = weaver.Add(step.Create(weaver, ref fresh));
                first ??= added;
            }

            if (first is null)
            {
                return "nothing added";
            }

            for (var i = 0; i < weaver.Instructions.Count; i++)
            {
                var instruction = weaver.Instructions[i];
                if (instruction.Operand is not null && instruction.Operand.Equals(existing) && (i < start || i > weaver.Pointer))
                {
                    instruction.Operand = first;
                }
            }

            return "injected";
        }
    }

    private sealed record Inject(int Position, List<Step> Steps) : Op
    {
        public override string Run(WeaverDriver weaver)
        {
            weaver.Pointer = Position;

            return InjectAndRedirect(weaver, Position, weaver.Instructions[Position], Steps);
        }

        public override string ToString() => $"inject at {Position}: {string.Join(" ", Steps)}";
    }

    private sealed record Modify(int Position, int RemoveCount, List<Step> Steps) : Op
    {
        public override string Run(WeaverDriver weaver)
        {
            weaver.Pointer = Position;
            if (!weaver.RemoveAfter(RemoveCount))
            {
                return "remove refused";
            }

            return weaver.Pointer >= weaver.Instructions.Count
                ? "index out of range"
                : InjectAndRedirect(weaver, Position, weaver.Instructions[weaver.Pointer], Steps);
        }

        public override string ToString() => $"modify at {Position} remove {RemoveCount}: {string.Join(" ", Steps)}";
    }

    private sealed record AddAfterOp(int Position, Step Step) : Op
    {
        public override string Run(WeaverDriver weaver)
        {
            Instruction? fresh = null;
            weaver.AddAfter(Position, Step.Create(weaver, ref fresh));

            return "added";
        }

        public override string ToString() => $"add after {Position}: {Step}";
    }

    private sealed record RemoveAfterOp(int Position, int Count) : Op
    {
        public override string Run(WeaverDriver weaver)
        {
            weaver.Pointer = Position;

            return weaver.RemoveAfter(Count).ToString();
        }

        public override string ToString() => $"remove {Count} at {Position}";
    }

    private sealed record Redirect(int From, int To) : Op
    {
        public override string Run(WeaverDriver weaver)
        {
            weaver.Instructions[From].Operand = weaver.Instructions[To];

            return "redirected";
        }

        public override string ToString() => $"redirect {From} to {To}";
    }

    /// <summary>
    /// An applied body as listing, handler indexes, opcodes, index-based operands and short branches out of range.
    /// </summary>
    private sealed record Shape(string Listing, string Handlers, OpCode[] OpCodes, string[] Operands, bool[] OutOfShortRange)
    {
        public static Shape Of(MethodBody body, ModuleDefinition module)
        {
            var weaver = new ILWeaver(body, module); // exact offsets, nothing promoted (only Apply promotes)
            var driver = WeaverDriver.New(body, module);
            var instructions = weaver.Instructions;
            var index = new Dictionary<Instruction, int>();
            for (var i = 0; i < instructions.Count; i++)
            {
                index[instructions[i]] = i;
            }

            string Operand(object? operand) => operand switch
            {
                Instruction target => "#" + index[target].ToString(CultureInfo.InvariantCulture),
                Instruction[] table => string.Join(",", table.Select(Operand)),
                _ => operand?.ToString() ?? string.Empty,
            };
            bool OutOfRange(Instruction i) =>
                BranchForms.IsShort(i.OpCode) && i.Operand is Instruction target &&
                (target.Offset >= i.Offset ? target.Offset - i.Offset > 129 : i.Offset - target.Offset > 126);

            return new Shape(
                weaver.ToString(),
                driver.Handlers(),
                [.. instructions.Select(i => i.OpCode)],
                [.. instructions.Select(i => Operand(i.Operand))],
                [.. instructions.Select(OutOfRange)]);
        }
    }

    private sealed class Tally
    {
        public int Identical { get; set; }

        public int PromotedAtApply { get; set; }

        public int LegacyThrew { get; set; }

        public int LegacyDangling { get; set; }

        public int Compared => Identical + PromotedAtApply;

        public override string ToString()
        {
            var text = new StringBuilder();
            text.Append(CultureInfo.InvariantCulture, $"identical {Identical}, promoted at Apply {PromotedAtApply}, ");
            text.Append(CultureInfo.InvariantCulture, $"stopped: legacy threw {LegacyThrew}, legacy dangling {LegacyDangling}");

            return text.ToString();
        }
    }
}
