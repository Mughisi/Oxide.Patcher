using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Patching;

/// <summary>
/// One method to weave in a test: compiled from C# by <see cref="CorpusCompiler"/> or built instruction by instruction with Cecil.
/// Owns the assembly it lives in.
/// </summary>
internal sealed class WeaverTestMethod : IDisposable
{
    private WeaverTestMethod(AssemblyDefinition assembly, MethodDefinition method)
    {
        Assembly = assembly;
        Method = method;
    }

    public AssemblyDefinition Assembly { get; }

    public MethodDefinition Method { get; }

    public MethodBody Body => Method.Body;

    public ModuleDefinition Module => Assembly.MainModule;

    /// <summary>
    /// Compiles <paramref name="source"/> and returns <paramref name="typeName"/>::<paramref name="methodName"/>.
    /// </summary>
    public static WeaverTestMethod Compile(string source, string typeName, string methodName)
    {
        var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(source, "Weave")));

        return new WeaverTestMethod(assembly, assembly.MainModule.GetType(typeName).Methods.Single(m => m.Name == methodName));
    }

    /// <summary>
    /// Builds a public static method <c>T::M</c> whose body <paramref name="emit"/> writes.
    /// </summary>
    public static WeaverTestMethod Build(Action<ILProcessor, MethodDefinition> emit, Func<ModuleDefinition, TypeReference>? returnType = null)
    {
        var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("Hand", new Version(1, 0)), "Hand", ModuleKind.Dll);
        var module = assembly.MainModule;
        var type = new TypeDefinition("", "T", TypeAttributes.Public | TypeAttributes.Class, module.TypeSystem.Object);
        module.Types.Add(type);
        var method = new MethodDefinition(
            "M",
            MethodAttributes.Public | MethodAttributes.Static,
            returnType?.Invoke(module) ?? module.TypeSystem.Void);
        type.Methods.Add(method);
        emit(method.Body.GetILProcessor(), method);

        return new WeaverTestMethod(assembly, method);
    }

    public ILWeaver Weaver() => new(Body, Module);

    /// <summary>
    /// Writes the assembly and reads it back; returns the same method from the re-read assembly.
    /// </summary>
    public (AssemblyDefinition Assembly, MethodDefinition Method) RoundTrip()
    {
        var stream = new MemoryStream();
        Assembly.Write(stream);
        stream.Position = 0;
        var reread = AssemblyDefinition.ReadAssembly(stream);
        var method = reread.MainModule.GetType(Method.DeclaringType.FullName).Methods.Single(m => m.Name == Method.Name);

        return (reread, method);
    }

    public void Dispose() => Assembly.Dispose();
}
