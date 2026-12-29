using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Diagnostics;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

public class StackDepthsTests
{
    private const string _source = """
        using System;
        public class Depths
        {
            public delegate int Add(int a, int b);
            public static int Run(Add add, int[] items, string text)
            {
                var total = 0;
                try { foreach (var item in items) { total += item > 3 ? add(item, 1) : -item; } }
                catch (InvalidOperationException e) when (e.Message == text) { total = text?.Length ?? 7; }
                finally { Console.WriteLine("{0} {1}", total, text); }
                switch (total) { case 0: return 1; case 1: return 2; case 2: return 3; case 3: throw new Exception(); default: return total; }
            }
            public void Nothing() { }
            public T Make<T>(ref T value, object o) where T : struct { value = default; return o is T t ? t : value; }
        }
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_jump_and_return_of_the_corpus_agrees_on_the_depth(bool optimized)
    {
        var image = optimized ? TestGame.CompileOptimized(_source, "Depths") : TestGame.Compile(_source, "Depths");
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image));

        Assert.Empty(Contradictions(assembly.MainModule));
    }

    [Fact]
    public void Every_jump_and_return_of_Assembly_CSharp_agrees_on_the_depth()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        Assert.SkipWhen(string.IsNullOrEmpty(managed), "OXIDE_TEST_RUST_MANAGED is not set");
        var assembly = new AssemblyLoader(new DiskAssemblyStore(managed), new DiagnosticList()).LoadOriginal("Assembly-CSharp.dll", null);

        Assert.Empty(Contradictions(assembly!.MainModule).Take(10));
    }

    /// <summary>
    /// In valid IL every way to reach an instruction leaves the same number of values, and a return leaves exactly the returned one.
    /// </summary>
    private static IEnumerable<string> Contradictions(ModuleDefinition module)
    {
        foreach (var method in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody && m.RVA != 0))
        {
            var il = method.Body.Instructions;
            var depths = StackDepths.Of(method.Body);
            var at = il.Select((instruction, i) => (instruction, i)).ToDictionary(p => p.instruction, p => depths[p.i]);
            for (var i = 0; i < il.Count; i++)
            {
                var code = il[i].OpCode.Code;
                var expected = code switch
                {
                    Code.Ret => method.ReturnType.MetadataType == MetadataType.Void ? 0 : 1,
                    Code.Throw => Math.Max(depths[i], 1),
                    Code.Endfinally => 0,
                    _ => depths[i]
                };
                var wrongTarget = code is Code.Br or Code.Br_S && at[(Instruction)il[i].Operand] != depths[i];
                if (depths[i] < 0 || depths[i] != expected || wrongTarget)
                {
                    yield return $"{method.FullName} {il[i]}: {depths[i]}";
                }
            }
        }
    }
}
