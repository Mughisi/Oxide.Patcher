using System.Reflection;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Patching;

/// <summary>
/// A small compiled assembly loaded the way the engine loads one, with a stand-in Oxide.Core beside it, for the modifier and field tests.
/// </summary>
internal sealed class ModifierFixture
{
    private ModifierFixture(AssemblyDefinition assembly, ModuleDefinition oxideCore, DiagnosticList diagnostics)
    {
        Assembly = assembly;
        OxideCore = oxideCore;
        Diagnostics = diagnostics;
    }

    /// <summary>
    /// The compiled assembly, as loaded from an in-memory folder.
    /// </summary>
    public AssemblyDefinition Assembly { get; }

    /// <summary>
    /// The stand-in Oxide.Core module.
    /// </summary>
    public ModuleDefinition OxideCore { get; }

    /// <summary>
    /// What the appliers reported.
    /// </summary>
    public DiagnosticList Diagnostics { get; }

    /// <summary>
    /// Compiles <paramref name="csharp"/> into <c>Target.dll</c> and loads it.
    /// </summary>
    /// <param name="csharp">The C# source.</param>
    /// <returns>The fixture.</returns>
    public static ModifierFixture Create(string csharp) => Create(Compile(csharp));

    /// <summary>
    /// Compiles <paramref name="csharp"/> into the bytes of <c>Target.dll</c>, to load several times with <see cref="Create(byte[])"/>.
    /// </summary>
    /// <param name="csharp">The C# source.</param>
    /// <returns>The assembly bytes.</returns>
    public static byte[] Compile(string csharp) => CorpusCompiler.Compile(csharp, "Target");

    /// <summary>
    /// Loads the bytes of a compiled <c>Target.dll</c>.
    /// </summary>
    /// <param name="target">The assembly bytes.</param>
    /// <returns>The fixture.</returns>
    public static ModifierFixture Create(byte[] target)
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Target.dll", target);
        store.Write("System.Runtime.dll", File.ReadAllBytes(Path.Combine(ReferenceDirectory(), "System.Runtime.dll")));
        store.Write("Oxide.Core.dll", FakeOxideCore.Build());
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(store, diagnostics);
        var assembly = loader.LoadOriginal("Target.dll", null) ?? throw new InvalidOperationException("The target assembly did not load.");
        var oxideCore = loader.LoadOriginal("Oxide.Core.dll", null) ?? throw new InvalidOperationException("Oxide.Core did not load.");

        return new ModifierFixture(assembly, oxideCore.MainModule, new DiagnosticList());
    }

    /// <summary>
    /// Gets a type of the assembly by its Cecil full name.
    /// </summary>
    /// <param name="name">The full name; nested types are written <c>Outer/Inner</c>.</param>
    /// <returns>The type.</returns>
    public TypeDefinition Type(string name) =>
        Assembly.MainModule.GetType(name) ?? throw new InvalidOperationException("No type " + name);

    /// <summary>
    /// Builds a modifier.
    /// </summary>
    /// <param name="type">What the modifier changes.</param>
    /// <param name="typeName">The Cecil full name of the type (of the target itself for a type modifier).</param>
    /// <param name="name">The member name.</param>
    /// <param name="signature">The exposure of the target as the project recorded it.</param>
    /// <param name="target">The exposure to apply.</param>
    /// <param name="parameters">The parameter types of a method.</param>
    /// <param name="flagged">True for a flagged modifier.</param>
    /// <returns>The modifier.</returns>
    public static ModifierDefinition Modifier(ModifierType type, string typeName, string name, Exposure[] signature, Exposure[] target, string[]? parameters = null, bool flagged = false) =>
        new($"{typeName}::{name}", "Target.dll", typeName, type, [.. target], new ModifierSignature([.. signature], name, "System.Object", [.. parameters ?? []]), "hash", flagged, flagged ? "flagged" : null);

    /// <summary>
    /// Builds a new field.
    /// </summary>
    /// <param name="typeName">The type the field is added to.</param>
    /// <param name="name">The field name.</param>
    /// <param name="fieldType">The <c>assembly|type</c> text of its type.</param>
    /// <param name="flagged">True for a flagged field.</param>
    /// <returns>The field.</returns>
    public static NewField Field(string typeName, string name, string fieldType, bool flagged = false) =>
        new(name, "Target.dll", typeName, fieldType, flagged, flagged ? "flagged" : null);

    private static string ReferenceDirectory() =>
        typeof(ModifierFixture).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "CorpusReferenceDirectory").Value!;
}
