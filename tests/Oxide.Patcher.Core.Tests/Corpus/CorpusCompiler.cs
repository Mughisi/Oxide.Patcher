using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Oxide.Patcher.Corpus;

/// <summary>
/// Compiles C# source into small in-memory test assemblies with Roslyn.
/// </summary>
public static class CorpusCompiler
{
    private static readonly Lazy<MetadataReference[]> _runtimeReferences = new(LoadRuntimeReferences);

    /// <summary>
    /// Compiles <paramref name="csharp"/> into a dll named <paramref name="assemblyName"/>.
    /// </summary>
    /// <param name="csharp">C# source text.</param>
    /// <param name="assemblyName">Simple name of the produced assembly.</param>
    /// <param name="references">Additional assemblies (as bytes) to reference.</param>
    /// <returns>The assembly bytes; throws <see cref="InvalidOperationException"/> listing the errors when compilation fails.</returns>
    public static byte[] Compile(string csharp, string assemblyName, params byte[][] references) =>
        Compile([csharp], assemblyName, references);

    /// <summary>
    /// Compiles several C# source files into one dll named <paramref name="assemblyName"/>.
    /// </summary>
    /// <param name="sources">The text of each source file.</param>
    /// <param name="assemblyName">Simple name of the produced assembly.</param>
    /// <param name="references">Additional assemblies (as bytes) to reference.</param>
    /// <returns>The assembly bytes; throws <see cref="InvalidOperationException"/> listing the errors when compilation fails.</returns>
    public static byte[] Compile(IReadOnlyList<string> sources, string assemblyName, params byte[][] references) =>
        CompileCore(sources, assemblyName, _runtimeReferences.Value, OutputKind.DynamicallyLinkedLibrary, references);

    /// <summary>
    /// Compiles a console program for the target framework (the .NET host of the Mono execution test).
    /// </summary>
    /// <param name="csharp">C# source text with a <c>Main</c> method.</param>
    /// <param name="assemblyName">Simple name of the produced assembly.</param>
    /// <returns>The assembly bytes; throws <see cref="InvalidOperationException"/> listing the errors when compilation fails.</returns>
    public static byte[] CompileProgram(string csharp, string assemblyName) =>
        CompileCore([csharp], assemblyName, _runtimeReferences.Value, OutputKind.ConsoleApplication, []);

    /// <summary>
    /// Compiles C# source against a system library of the caller's choice instead of the target framework's reference assemblies, for
    /// example a Mono or Unity <c>mscorlib.dll</c> (the Mono execution test).
    /// </summary>
    /// <param name="sources">The text of each source file.</param>
    /// <param name="assemblyName">Simple name of the produced assembly.</param>
    /// <param name="systemLibraries">The system assemblies (as bytes), for example <c>mscorlib.dll</c>.</param>
    /// <param name="kind">A library or a console program.</param>
    /// <param name="references">Additional assemblies (as bytes) to reference.</param>
    /// <returns>The assembly bytes; throws <see cref="InvalidOperationException"/> listing the errors when compilation fails.</returns>
    public static byte[] CompileAgainst(IReadOnlyList<string> sources, string assemblyName, IEnumerable<byte[]> systemLibraries, OutputKind kind, params byte[][] references) =>
        CompileCore(sources, assemblyName, [.. systemLibraries.Select(image => MetadataReference.CreateFromImage(image))], kind, references);

    private static byte[] CompileCore(IReadOnlyList<string> sources, string assemblyName, IEnumerable<MetadataReference> systemReferences, OutputKind kind, byte[][] references)
    {
        var syntaxTrees = sources
            .Select(text => CSharpSyntaxTree.ParseText(SourceText.From(text), new CSharpParseOptions(LanguageVersion.Latest)))
            .ToArray();

        var metadata = new List<MetadataReference>(systemReferences);
        foreach (var reference in references)
        {
            metadata.Add(MetadataReference.CreateFromImage(reference));
        }

        var options = new CSharpCompilationOptions(
            kind,
            optimizationLevel: OptimizationLevel.Debug,
            allowUnsafe: true,
            deterministic: true);

        var compilation = CSharpCompilation.Create(assemblyName, syntaxTrees, metadata, options);

        using var output = new MemoryStream();
        var result = compilation.Emit(output);
        if (!result.Success)
        {
            var errors = string.Join(Environment.NewLine, result.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.ToString()));
            throw new InvalidOperationException($"Corpus compilation of '{assemblyName}' failed:{Environment.NewLine}{errors}");
        }

        return output.ToArray();
    }

    private static MetadataReference[] LoadRuntimeReferences()
    {
        var directory = typeof(CorpusCompiler).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "CorpusReferenceDirectory")?.Value;

        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            throw new InvalidOperationException(
                "The reference assembly directory was not embedded by the build (see EmbedCorpusReferenceDirectory in the test csproj).");
        }

        return Directory.EnumerateFiles(directory, "*.dll")
            .Select(f => (MetadataReference)MetadataReference.CreateFromFile(f))
            .ToArray();
    }
}
