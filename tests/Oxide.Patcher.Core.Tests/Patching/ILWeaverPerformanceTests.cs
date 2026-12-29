using System.Diagnostics;
using Mono.Cecil.Cil;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The weaver's time budget. The test is in the non-parallel <see cref="TimingSerial"/> collection, because other tests running beside it make it miss the budget.
/// </summary>
[Collection(TimingSerial.Name)]
public sealed class ILWeaverPerformanceTests
{
    [Fact]
    public void Inserting_5000_instructions_into_a_20000_instruction_method_takes_under_three_seconds()
    {
        using var method = WeaverTestMethod.Build((il, _) =>
        {
            var instructions = Enumerable.Range(0, 20_000).Select(_ => il.Create(OpCodes.Nop)).ToArray();
            for (var i = 0; i + 10 < instructions.Length; i += 100)
            {
                instructions[i].OpCode = OpCodes.Br_S;
                instructions[i].Operand = instructions[i + 10];
                instructions[i + 50].OpCode = OpCodes.Br_S;
                instructions[i + 50].Operand = instructions[i + 45];
            }

            foreach (var instruction in instructions)
            {
                il.Append(instruction);
            }

            il.Emit(OpCodes.Ret);
        });
        var stopwatch = Stopwatch.StartNew();

        var weaver = method.Weaver();
        for (var i = 0; i < 5_000; i++)
        {
            if (i % 50 == 0)
            {
                weaver.Pointer = i * 37 % weaver.Instructions.Count; // a new hook every 50 instructions
            }

            weaver.Add(i % 10 == 0 ? ILWeaver.Ldc_I4_n(1000) : ILWeaverTests.Nop());
        }

        weaver.Apply(method.Body);
        stopwatch.Stop();

        Assert.Equal(25_001, method.Body.Instructions.Count);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"took {stopwatch.Elapsed}");
        ILWeaverTests.AssertOffsetsAndLinks(weaver);
    }
}

/// <summary>
/// Tests with a time budget: run one at a time, after the parallel tests.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimingSerial
{
    /// <summary>
    /// The collection name.
    /// </summary>
    public const string Name = "Timing";
}
