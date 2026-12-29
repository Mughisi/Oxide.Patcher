using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Decompile.Models;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// The names the decompiled code gives a method's IL locals, and where in the text each is in scope.
/// </summary>
public class DecompiledLocalTests
{
    private const string _source = """
        using System.Collections.Generic;

        public class Sample
        {
            public static void Use(int x) { }

            public static int GetTotal() { return 1; }

            public static int GetCount() { return 2; }

            public static List<int> GetList() { return null; }

            public void Whole(int a) { int total = GetTotal(); Use(1); Use(total); for (int i = 0; i < a; i++) { Use(i); } Use(total); }

            public void Block(int a) { if (a > 1) { int count = GetCount(); Use(1); Use(count); Use(count); } else { int total = GetTotal(); Use(2); Use(total); Use(total); } Use(3); }

            public void Condition(int a) { if (a > 3) { Use(a); } Use(4); }

            public void Shared() { { int count = GetCount(); Use(1); Use(count); Use(count); } foreach (int x in GetList()) { Use(x); Use(x); } }

            public IEnumerable<int> Iterator() { int total = GetTotal(); yield return total; Use(total); }
        }
        """;

    private static readonly byte[] _image = TestGame.Compile(_source, "Game");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<DecompiledMethod> DecompileAsync(string method, byte[]? image = null)
    {
        image ??= _image;
        using var session = new DecompilerSession(TestGame.Folder(("Game.dll", image), ("System.Collections.dll", TestGame.Reference("System.Collections.dll"))));
        var result = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "Sample", method), Token);
        Assert.True(result.Outcome == DecompileOutcome.Ok, result.Message);

        return result.Method!;
    }

    private static int LineOf(DecompiledMethod code, string start)
    {
        var lines = code.Text.Split('\n');
        var index = Array.FindIndex(lines, line => line.Trim().StartsWith(start, StringComparison.Ordinal));
        Assert.True(index >= 0, $"No line starts with '{start}' in:\n{code.Text}");

        return index + 1;
    }

    /// <summary>
    /// The line of the brace that closes the block opened after <paramref name="line"/>.
    /// </summary>
    private static int ClosingBrace(DecompiledMethod code, int line)
    {
        var lines = code.Text.Split('\n');
        var indent = lines[line - 1].Length - lines[line - 1].TrimStart().Length;

        return Array.FindIndex(lines, line, text => text.TrimEnd() == new string(' ', indent) + "}") + 1;
    }

    [Fact]
    public async Task A_local_has_the_name_the_code_shows_and_the_lines_it_is_in_scope()
    {
        var code = await DecompileAsync("Whole");

        var total = Assert.Single(code.Locals, static local => local.Name == "total");
        Assert.Equal(0, total.Index);
        Assert.Null(total.ScopeStatement);
        Assert.Equal(LineOf(code, "{"), total.ScopeStartLine);
        Assert.Equal(ClosingBrace(code, LineOf(code, "public void Whole")), total.ScopeEndLine);

        var counter = Assert.Single(code.Locals, static local => local.Name == "i");
        Assert.Equal("for", counter.ScopeStatement);
        Assert.Equal(LineOf(code, "for ("), counter.ScopeStartLine);
        Assert.Equal(ClosingBrace(code, counter.ScopeStartLine), counter.ScopeEndLine);
    }

    [Fact]
    public async Task A_local_of_an_if_block_ends_with_it()
    {
        var code = await DecompileAsync("Block");

        var count = Assert.Single(code.Locals, static local => local.Name == "count");
        Assert.Equal("if", count.ScopeStatement);
        Assert.Equal(LineOf(code, "if ("), count.ScopeStartLine);
        Assert.Equal(ClosingBrace(code, count.ScopeStartLine), count.ScopeEndLine);

        var total = Assert.Single(code.Locals, static local => local.Name == "total");
        Assert.Equal("else", total.ScopeStatement);
        Assert.Equal(LineOf(code, "else"), total.ScopeStartLine);
        Assert.Equal(ClosingBrace(code, total.ScopeStartLine), total.ScopeEndLine);
    }

    [Fact]
    public async Task A_local_the_code_does_not_show_is_left_out()
    {
        // A debug build keeps the result of the condition in a local; the decompiled condition has none.
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(_image));
        Assert.NotEmpty(assembly.MainModule.GetType("Sample").Methods.Single(m => m.Name == "Condition").Body.Variables);

        var code = await DecompileAsync("Condition");

        Assert.Empty(code.Locals);
    }

    [Fact]
    public async Task One_IL_local_shown_under_two_names_gives_two_entries()
    {
        // Some compilers give locals that never live at the same time one slot; this puts two of them into one.
        var code = await DecompileAsync("Shared", WithOneSlot("Shared"));

        var shared = code.Locals.Where(static local => local.Index == 0).OrderBy(static local => local.ScopeStartLine).ToList();
        Assert.Equal(["count", "item"], shared.Select(static local => local.Name));
        Assert.Equal([null, "foreach"], shared.Select(static local => local.ScopeStatement));
        Assert.Equal(LineOf(code, "foreach ("), shared[1].ScopeStartLine);
    }

    [Fact]
    public async Task An_iterator_lists_no_locals()
    {
        // The code shown is that of another method, whose locals are not this method's.
        var code = await DecompileAsync("Iterator");

        Assert.NotNull(code.NoMapReason);
        Assert.Empty(code.Locals);
    }

    /// <summary>
    /// The game with every <c>int</c> local of a method moved into its first one.
    /// </summary>
    private static byte[] WithOneSlot(string name)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(_image));
        var body = assembly.MainModule.GetType("Sample").Methods.Single(m => m.Name == name).Body;
        var kept = body.Variables[0];
        foreach (var instruction in body.Instructions)
        {
            var variable = instruction.OpCode.Code switch
            {
                Code.Ldloc_0 or Code.Stloc_0 => body.Variables[0],
                Code.Ldloc_1 or Code.Stloc_1 => body.Variables[1],
                Code.Ldloc_2 or Code.Stloc_2 => body.Variables[2],
                Code.Ldloc_3 or Code.Stloc_3 => body.Variables[3],
                _ => instruction.Operand as VariableDefinition,
            };
            if (variable?.VariableType.FullName != kept.VariableType.FullName)
            {
                continue;
            }

            instruction.OpCode = instruction.OpCode.Name.StartsWith("ldloc", StringComparison.Ordinal) ? OpCodes.Ldloc : OpCodes.Stloc;
            instruction.Operand = kept;
        }

        using var output = new MemoryStream();
        assembly.Write(output);

        return output.ToArray();
    }
}
