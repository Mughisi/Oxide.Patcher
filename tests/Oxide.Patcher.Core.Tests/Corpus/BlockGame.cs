using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Patching;

namespace Oxide.Patcher.Corpus;

/// <summary>
/// One method body with exception blocks: <c>Use(n)</c> logs a number, <c>a</c> is the argument.
/// </summary>
/// <param name="Name">The name, unique; the methods made from it start with it.</param>
/// <param name="Code">The C# statements, without a return.</param>
public sealed record BlockCase(string Name, string Code);

/// <summary>
/// Small optimised game assemblies whose methods have try, catch, filter, finally and fault blocks, and a program that runs every method of a patched
/// one and prints what it logged. The program is the same for .NET (in process) and Mono. A hook logs <c>H</c>; it asks the method to return when
/// <c>HookLog.Stop</c> is set.
/// </summary>
internal static class BlockGame
{
    public const string File = "Game.dll";
    public const string Type = "Game";

    /// <summary>
    /// The case whose finally block is turned into a fault block, which C# has no syntax for.
    /// </summary>
    public const string Fault = "Fault";

    /// <summary>
    /// As <see cref="Fault"/>, for the outer of two finally blocks, whose try block a <c>leave</c> jumps back to the start of.
    /// </summary>
    public const string LeaveToFault = "LeaveToFault";

    /// <summary>
    /// The case whose catch block is moved away from its try block, so that the try block ends at ordinary code of the method.
    /// </summary>
    public const string Apart = "Apart";

    // A separate assembly: the engine refuses a game that already calls Oxide.
    private const string _log = """
        public static class HookLog
        {
            public static string Text = "";
            public static bool Stop;
            public static void Write(string value) { Text += (Text.Length == 0 ? "" : " ") + value; }
            public static bool Hit() { Write("H"); return Stop; }
        }
        """;

    private const string _core = """
        namespace Oxide.Core
        {
            public static class Interface { public static object CallHook(string name) { return HookLog.Hit() ? (object)99 : null; } }
        }
        """;

    private const string _runner = """
        using System;
        using System.Reflection;
        public static class Program
        {
            public static string All()
            {
                var lines = "";
                foreach (var method in typeof(Game).GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (method.Name == "Use") continue;
                    foreach (var stop in new[] { false, true })
                    {
                        for (var a = 0; a <= 2; a++)
                        {
                            HookLog.Text = "";
                            HookLog.Stop = stop;
                            string end;
                            try { var result = method.Invoke(null, new object[] { a }); end = result == null ? "" : "=" + result; }
                            catch (TargetInvocationException ex) { end = ex.InnerException.GetType().Name; }
                            lines += method.Name + (stop ? " stop " : " go ") + a + ": " + (HookLog.Text + " " + end).Trim() + "\n";
                        }
                    }
                }
                return lines;
            }
            public static int Main() { Console.Write(All()); return 0; }
        }
        """;

    /// <summary>
    /// Compiles the game and what it needs against <paramref name="mscorlib"/> (Mono) or the target framework (null).
    /// </summary>
    /// <param name="methods">The name of each method, whether it returns a number (7, at its end), and its body.</param>
    /// <param name="mscorlib">The system library.</param>
    public static (byte[] Game, byte[] Core, byte[] Log) Compile(IEnumerable<(string Name, bool Value, BlockCase Case)> methods, byte[]? mscorlib = null)
    {
        var log = CompileOne(_log, "HookLog", mscorlib, OutputKind.DynamicallyLinkedLibrary);
        var core = CompileOne(_core, "Oxide.Core", mscorlib, OutputKind.DynamicallyLinkedLibrary, log);
        var list = methods.ToList();
        var members = list.Select(m => $"public static {(m.Value ? "int" : "void")} {m.Name}(int a) {{ {m.Case.Code} {(m.Value ? "return 7; " : string.Empty)}}}");
        var source = "using System; public static class Game { public static void Use(int x) { HookLog.Write(x.ToString()); }\n" + string.Join("\n", members) + "\n}";
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(CompileOne(source, "Game", mscorlib, OutputKind.DynamicallyLinkedLibrary, log)));
        var byName = assembly.MainModule.GetType(Type).Methods.ToDictionary(m => m.Name, StringComparer.Ordinal);
        foreach (var (name, _, block) in list)
        {
            if (block.Name == Fault)
            {
                byName[name].Body.ExceptionHandlers.Single().HandlerType = ExceptionHandlerType.Fault;
            }
            else if (block.Name == LeaveToFault)
            {
                byName[name].Body.ExceptionHandlers[^1].HandlerType = ExceptionHandlerType.Fault;
            }
            else if (block.Name == Apart)
            {
                MoveHandlerToTheEnd(byName[name].Body);
            }
        }

        using var output = new MemoryStream();
        assembly.Write(output);

        return (output.ToArray(), core, log);
    }

    /// <summary>
    /// The console program that prints the log of every method.
    /// </summary>
    public static byte[] Runner(byte[] game, byte[] log, byte[]? mscorlib = null) =>
        CompileOne(_runner, "Runner", mscorlib, OutputKind.ConsoleApplication, game, log);

    /// <summary>
    /// Runs every method of a patched game in process: by name, stop flag and argument (<c>Name go 1</c>), what it logged and how it ended.
    /// </summary>
    public static Dictionary<string, string> Run(byte[] game, byte[] core, byte[] log)
    {
        var context = new AssemblyLoadContext("block game", isCollectible: true);
        try
        {
            foreach (var image in new[] { log, core, game })
            {
                context.LoadFromStream(new MemoryStream(image));
            }

            var runner = context.LoadFromStream(new MemoryStream(Runner(game, log)));

            return Parse(((string)runner.GetType("Program")!.GetMethod("All")!.Invoke(null, null)!).Split('\n'));
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// The lines the program printed, by what was run.
    /// </summary>
    public static Dictionary<string, string> Parse(IEnumerable<string> lines) =>
        lines.Where(l => l.Length > 0).Select(l => l.Split(':', 2)).ToDictionary(p => p[0], p => p[1].Trim(), StringComparer.Ordinal);

    // "try { A } catch { B } C; ret" becomes "try { A } C; ret; catch { B }".
    private static void MoveHandlerToTheEnd(MethodBody body)
    {
        var handler = body.ExceptionHandlers.Single();
        var il = body.Instructions;
        var first = il.IndexOf(handler.HandlerStart);
        var moved = il.Skip(first).Take(il.IndexOf(handler.HandlerEnd) - first).ToList();
        if (il[^1].OpCode.Code is not Code.Ret || moved[^1].OpCode.Code is not (Code.Leave or Code.Leave_S))
        {
            throw new InvalidOperationException("The compiler laid the method out differently.");
        }

        handler.TryEnd = handler.HandlerEnd;
        foreach (var instruction in moved)
        {
            il.Remove(instruction);
        }

        foreach (var instruction in moved)
        {
            il.Add(instruction);
        }

        handler.HandlerEnd = null;
    }

    private static byte[] CompileOne(string source, string name, byte[]? mscorlib, OutputKind kind, params byte[][] references)
    {
        IEnumerable<MetadataReference> system = mscorlib is null
            ? Directory.EnumerateFiles(PatchEngineFixture.ReferenceDirectory(), "*.dll").Select(f => MetadataReference.CreateFromFile(f))
            : [MetadataReference.CreateFromImage(mscorlib)];
        var compilation = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source)],
            [.. system, .. references.Select(r => MetadataReference.CreateFromImage(r))],
            new CSharpCompilationOptions(kind, optimizationLevel: OptimizationLevel.Release, deterministic: true));
        using var output = new MemoryStream();
        var result = compilation.Emit(output);

        return result.Success ? output.ToArray() : throw new InvalidOperationException(string.Join(Environment.NewLine, result.Diagnostics));
    }
}
