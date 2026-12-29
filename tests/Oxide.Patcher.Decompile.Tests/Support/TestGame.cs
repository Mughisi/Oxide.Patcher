using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// Builds small game folders (an <see cref="InMemoryAssemblyStore"/> of Roslyn-compiled corpus assemblies) and the method keys a hook would carry.
/// </summary>
internal static class TestGame
{
    private static readonly Lazy<byte[]> _systemRuntime = new(LoadSystemRuntime);

    /// <summary>
    /// The reference assembly <c>System.Runtime.dll</c> the corpus is compiled against.
    /// </summary>
    public static byte[] SystemRuntime => _systemRuntime.Value;

    /// <summary>
    /// A folder holding the given assemblies plus the reference assembly <c>System.Runtime.dll</c> the corpus is compiled against, so ILSpy has a core library.
    /// </summary>
    public static InMemoryAssemblyStore Folder(params (string File, byte[] Image)[] files)
    {
        var store = new InMemoryAssemblyStore();
        store.Write("System.Runtime.dll", _systemRuntime.Value);
        foreach (var (file, image) in files)
        {
            store.Write(file, image);
        }

        return store;
    }

    /// <summary>
    /// Compiles a corpus assembly.
    /// </summary>
    public static byte[] Compile(string source, string assemblyName, params byte[][] references) =>
        CorpusCompiler.Compile(source, assemblyName, references);

    /// <summary>
    /// Compiles a corpus assembly the way a game ships it: optimised, so without <c>nop</c>s and with jumps folded together.
    /// </summary>
    public static byte[] CompileOptimized(string source, string assemblyName, params byte[][] references)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            Directory.EnumerateFiles(ReferenceDirectory(), "*.dll").Select(f => MetadataReference.CreateFromFile(f)).Concat(references.Select(r => MetadataReference.CreateFromImage(r))),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, deterministic: true));
        using var output = new MemoryStream();
        var result = compilation.Emit(output);

        return result.Success ? output.ToArray() : throw new InvalidOperationException(string.Join(Environment.NewLine, result.Diagnostics));
    }

    /// <summary>
    /// The key of the first method called <paramref name="method"/> of <paramref name="type"/> in an assembly image, as a hook stores it.
    /// </summary>
    /// <param name="image">The assembly.</param>
    /// <param name="assemblyFile">The assembly file name the key carries.</param>
    /// <param name="type">The Cecil full name of the declaring type.</param>
    /// <param name="method">The method name.</param>
    /// <param name="parameters">The full names of the parameter types when the name is overloaded; null takes the first method of that name.</param>
    public static MethodKey KeyOf(byte[] image, string assemblyFile, string type, string method, string[]? parameters = null) =>
        KeyOf(image, assemblyFile, m => m.DeclaringType.FullName == type && m.Name == method && (parameters is null || m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(parameters)));

    /// <summary>
    /// The key of the first method of an assembly image that satisfies <paramref name="match"/>.
    /// </summary>
    public static MethodKey KeyOf(byte[] image, string assemblyFile, Func<MethodDefinition, bool> match)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image));
        var found = assembly.MainModule.GetTypes().SelectMany(t => t.Methods).First(match);

        return new MethodKey(assemblyFile, found.DeclaringType.FullName, MethodSignatures.Of(found));
    }

    /// <summary>
    /// The same key with another method name, which no assembly has.
    /// </summary>
    public static MethodKey Renamed(MethodKey key, string name) => key with { Signature = key.Signature with { Name = name } };

    /// <summary>
    /// One of the reference assemblies the corpus is compiled against, for a folder whose code uses types outside <c>System.Runtime.dll</c>.
    /// </summary>
    public static byte[] Reference(string file) => File.ReadAllBytes(Path.Combine(ReferenceDirectory(), file));

    private static byte[] LoadSystemRuntime() => Reference("System.Runtime.dll");

    private static string ReferenceDirectory() => typeof(CorpusCompiler).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .First(a => a.Key == "CorpusReferenceDirectory").Value!;
}
