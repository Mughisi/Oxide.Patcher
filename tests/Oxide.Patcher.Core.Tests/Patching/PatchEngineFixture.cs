using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.Logging;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Patching;

/// <summary>
/// A hook kind no shipped applier knows; tests give it a fake applier.
/// </summary>
internal sealed record FakeHook(HookId Id, string Name, string AssemblyName, string TypeName, MethodSignature Signature, string? BaseHookName = null, int Order = 0)
    : HookDefinition(Id, Name, Name, null, null, AssemblyName, TypeName, Signature, "hash", false, null, BaseHookName, Order, null);

/// <summary>
/// An applier for <see cref="FakeHook"/> that runs a callback.
/// </summary>
internal sealed class FakeApplier(Func<FakeHook, HookApplyContext, HookResult> apply) : IHookApplier
{
    public Type HookType => typeof(FakeHook);

    public HookResult Apply(HookDefinition hook, HookApplyContext context) => apply((FakeHook)hook, context);
}

/// <summary>
/// An <see cref="ILogger{T}"/> that keeps every formatted line.
/// </summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Add((logLevel, formatter(state, exception)));
}

/// <summary>
/// A folder for the engine: an <see cref="InMemoryAssemblyStore"/> that records every write and can be told to fail one, holding small compiled
/// game assemblies, the stand-in Oxide.Core and System.Runtime.
/// </summary>
internal sealed class EngineStore : IAssemblySource, IAssemblySink
{
    private readonly InMemoryAssemblyStore _inner = new();

    /// <summary>
    /// Every write, in order, with the bytes written.
    /// </summary>
    public List<(string Path, byte[] Content)> Writes { get; } = [];

    /// <summary>
    /// A path whose write throws <see cref="IOException"/>; null fails none.
    /// </summary>
    public string? FailWritesTo { get; set; }

    public bool Exists(string relativePath) => _inner.Exists(relativePath);

    public Stream OpenRead(string relativePath) => _inner.OpenRead(relativePath);

    public IEnumerable<string> EnumerateFiles(string searchPattern) => _inner.EnumerateFiles(searchPattern);

    public void Write(string relativePath, ReadOnlyMemory<byte> content)
    {
        if (relativePath == FailWritesTo)
        {
            throw new IOException("disk full");
        }

        Writes.Add((relativePath, content.ToArray()));
        _inner.Write(relativePath, content);
    }

    /// <summary>
    /// Every delete, in order.
    /// </summary>
    public List<string> Deletes { get; } = [];

    public void Delete(string relativePath)
    {
        Deletes.Add(relativePath);
        _inner.Delete(relativePath);
    }

    /// <summary>
    /// Puts a file in place without recording it as a write.
    /// </summary>
    public void Seed(string relativePath, byte[] content) => _inner.Write(relativePath, content);

    public byte[] Read(string relativePath)
    {
        using var stream = _inner.OpenRead(relativePath);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);

        return copy.ToArray();
    }

    /// <summary>
    /// Reads an assembly of the folder with Cecil, for assertions.
    /// </summary>
    public AssemblyDefinition Assembly(string relativePath) => AssemblyDefinition.ReadAssembly(new MemoryStream(Read(relativePath)));

    /// <summary>
    /// A copy of every file and its bytes.
    /// </summary>
    public Dictionary<string, byte[]> Files() => _inner.EnumerateFiles("*").ToDictionary(p => p, Read);
}

/// <summary>
/// An output that can only be written, so the engine cannot know what it held before; it records every call and can fail one path.
/// </summary>
internal sealed class WriteOnlySink(EngineStore inner, string failWritesTo) : IAssemblySink
{
    public List<string> Writes { get; } = [];

    public List<string> Deletes { get; } = [];

    public void Write(string relativePath, ReadOnlyMemory<byte> content)
    {
        if (relativePath == failWritesTo)
        {
            throw new IOException("disk full");
        }

        Writes.Add(relativePath);
        inner.Seed(relativePath, content.ToArray());
    }

    public void Delete(string relativePath) => Deletes.Add(relativePath);
}

/// <summary>
/// Builds what an engine test needs: the folder, projects and hooks.
/// </summary>
internal static class PatchEngineFixture
{
    /// <summary>
    /// Compiles each (file name, C# source) into the folder next to Oxide.Core.dll and System.Runtime.dll.
    /// </summary>
    public static EngineStore Store(params (string FileName, string Source)[] assemblies)
    {
        var store = new EngineStore();
        var oxideCore = FakeOxideCore.Build();
        store.Seed("Oxide.Core.dll", oxideCore);
        store.Seed("System.Runtime.dll", File.ReadAllBytes(Path.Combine(ReferenceDirectory(), "System.Runtime.dll")));
        foreach (var (fileName, source) in assemblies)
        {
            store.Seed(fileName, CorpusCompiler.Compile(source, Path.GetFileNameWithoutExtension(fileName), oxideCore));
        }

        return store;
    }

    /// <summary>
    /// Like <see cref="Store"/>, but the game assemblies reference <c>mscorlib</c> as their only core library, as the Mono build of Rust does; the IL is the same.
    /// </summary>
    /// <remarks>
    /// The fake Oxide.Core still references System.Runtime, which stays seeded.
    /// </remarks>
    public static EngineStore StoreAgainstMscorlib(params (string FileName, string Source)[] assemblies)
    {
        var store = Store(assemblies);
        store.Seed("mscorlib.dll", Rename(File.ReadAllBytes(Path.Combine(ReferenceDirectory(), "System.Runtime.dll")), assemblyName: "mscorlib"));
        foreach (var (fileName, _) in assemblies)
        {
            store.Seed(fileName, Rename(store.Read(fileName), referenceFrom: "System.Runtime", referenceTo: "mscorlib"));
        }

        return store;
    }

    private static byte[] Rename(byte[] image, string? assemblyName = null, string? referenceFrom = null, string? referenceTo = null)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image));
        if (assemblyName is not null)
        {
            assembly.Name.Name = assemblyName;
            assembly.MainModule.Name = assemblyName + ".dll";
        }

        if (referenceFrom is not null)
        {
            assembly.MainModule.AssemblyReferences.Single(r => r.Name == referenceFrom).Name = referenceTo!;
        }

        using var output = new MemoryStream();
        assembly.Write(output);

        return output.ToArray();
    }

    public static PatchEngine Engine(ILogger<PatchEngine>? logger = null, params IHookApplier[] extra) =>
        new([new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier(), .. extra], new ModifierApplier(), new FieldInjector(), logger ?? new CapturingLogger<PatchEngine>());

    /// <summary>
    /// One base layer holding the manifests, merged as the engine gets it.
    /// </summary>
    public static ResolvedProject Project(params Manifest[] manifests) =>
        new LayerMerger().Merge(new Project("Test", "unused", null, [new Layer("base", LayerRole.Base, false, null, [.. manifests])]));

    public static Manifest Manifest(string assembly, IEnumerable<HookDefinition>? hooks = null, IEnumerable<ModifierDefinition>? modifiers = null, IEnumerable<NewField>? fields = null) =>
        new(assembly, [.. hooks ?? []], [.. modifiers ?? []], [.. fields ?? []]);

    public static MethodSignature Signature(string method, MethodExposure exposure = MethodExposure.Public, string returnType = "System.Void", params string[] parameters) =>
        new(exposure, returnType, method, [.. parameters]);

    public static SimpleHook Simple(string assembly, string type, MethodSignature signature, string name, int index = 0, int order = 0, string? baseHook = null, bool flagged = false,
        ReturnBehavior returnBehavior = ReturnBehavior.Continue) =>
        new(HookId.From(assembly, type, signature, name), name, name, null, null, assembly, type, signature, "hash", flagged, flagged ? "the method changed" : null, baseHook, order, null)
        {
            InjectionIndex = index,
            ReturnBehavior = returnBehavior,
        };

    public static ModifyHook Modify(string assembly, string type, MethodSignature signature, string name, int index, IEnumerable<InstructionData> instructions, int order = 0) =>
        new(HookId.From(assembly, type, signature, name), name, name, null, null, assembly, type, signature, "hash", false, null, null, order, null)
        {
            InjectionIndex = index,
            Instructions = [.. instructions],
        };

    public static FakeHook Fake(string assembly, string type, MethodSignature signature, string name, int order = 0) =>
        new(HookId.From(assembly, type, signature, name), name, assembly, type, signature, null, order);

    public static ModifierDefinition Modifier(string assembly, ModifierType type, string typeName, string name, Exposure from, Exposure to, bool flagged = false) =>
        new($"{typeName}::{name}", assembly, typeName, type, [to], new ModifierSignature([from], name, "System.Object", []), "hash", flagged, flagged ? "flagged" : null);

    public static NewField Field(string assembly, string typeName, string name, string fieldType, bool flagged = false) =>
        new(name, assembly, typeName, fieldType, flagged, flagged ? "flagged" : null);

    /// <summary>
    /// Patches the folder in place; <paramref name="ct"/> defaults to the test's token. Without <paramref name="options"/> verification is off,
    /// whatever the default of <see cref="PatchOptions.Verify"/>.
    /// </summary>
    public static Task<PatchReport> Run(PatchEngine engine, ResolvedProject project, EngineStore store, PatchOptions? options = null, IProgress<PatchProgress>? progress = null, CancellationToken? ct = null) =>
        engine.PatchAsync(project, options ?? new PatchOptions(Verify: false), store, store, progress, ct ?? Xunit.TestContext.Current.CancellationToken);

    /// <summary>
    /// The IL of a method of an assembly in the folder, one instruction per line.
    /// </summary>
    public static string[] Lines(EngineStore store, string file, string type, string method) =>
        IlAssert.Dump(store.Assembly(file).MainModule.GetType(type).Methods.Single(m => m.Name == method)).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    public static ImmutableArray<HookOutcome> Outcomes(PatchReport report) => [.. report.Hooks.Select(h => h.Outcome)];

    /// <summary>
    /// Writes the invalid two-byte opcode <c>FE FF</c> at the start of a method's IL, so that Cecil throws <see cref="IndexOutOfRangeException"/>
    /// when the body is read (a lazy read of corrupt metadata, not one of the exception types a patcher would expect).
    /// </summary>
    public static byte[] CorruptFirstOpcode(byte[] image, string type, string method)
    {
        int rva;
        using (var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image)))
        {
            rva = assembly.MainModule.GetType(type).Methods.Single(m => m.Name == method).RVA;
        }

        var section = new PEHeaders(new MemoryStream(image)).SectionHeaders.First(h => rva >= h.VirtualAddress && rva < h.VirtualAddress + h.VirtualSize);
        var offset = rva - section.VirtualAddress + section.PointerToRawData;
        var copy = (byte[])image.Clone();
        var header = (copy[offset] & 3) == 3 ? 12 : 1;
        copy[offset + header] = 0xFE;
        copy[offset + header + 1] = 0xFF;

        return copy;
    }

    /// <summary>
    /// The folder of the reference assemblies the corpus is compiled against (System.Runtime.dll, mscorlib.dll, ...).
    /// </summary>
    internal static string ReferenceDirectory() =>
        typeof(PatchEngineFixture).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "CorpusReferenceDirectory").Value!;
}
