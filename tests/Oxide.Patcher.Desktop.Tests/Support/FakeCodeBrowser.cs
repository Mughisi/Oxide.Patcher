using System.Collections.Immutable;
using Oxide.Patcher.Decompile.Browsing;
using Oxide.Patcher.Decompile.Browsing.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Desktop.Tests.Support;

/// <summary>
/// An <see cref="IAssemblyBrowser"/> that answers from what a test puts into it.
/// </summary>
internal sealed class FakeCodeBrowser : IAssemblyBrowser
{
    public List<string> Names { get; } = [];

    public Dictionary<(string Assembly, string Namespace), List<TypeSummary>> Types { get; } = [];

    public Dictionary<(string Assembly, string Type), List<MemberSummary>> Members { get; } = [];

    /// <summary>
    /// What every search finds.
    /// </summary>
    public List<SearchResult> Found { get; } = [];

    /// <summary>
    /// How often the assemblies were listed.
    /// </summary>
    public int Listings { get; private set; }

    public static MethodSignature Heal { get; } = new(MethodExposure.Public, "System.Void", "Heal", ["System.Single"]);

    /// <summary>
    /// The method the hooks of the test projects are on.
    /// </summary>
    public static MethodSignature Hurt { get; } = new(MethodExposure.Public, "System.Void", "Hurt", ["System.Single", "System.String"]);

    /// <summary>
    /// Adds a type; its members are <paramref name="members"/>.
    /// </summary>
    public void Add(string assembly, string @namespace, string type, params MemberSummary[] members)
    {
        if (!Names.Contains(assembly))
        {
            Names.Add(assembly);
        }

        if (!Types.TryGetValue((assembly, @namespace), out var types))
        {
            Types[(assembly, @namespace)] = types = [];
        }

        var full = @namespace.Length == 0 ? type : @namespace + "." + type;
        types.Add(Summary(assembly, full, type, @namespace));
        Members[(assembly, full)] = [.. members];
    }

    public static TypeSummary Summary(string assembly, string fullName, string name, string @namespace, bool generated = false) =>
        new(assembly, fullName, name, @namespace, TypeKind.Class, "public class " + name, generated, fullName.Contains('/', StringComparison.Ordinal));

    public static MemberSummary Method(MethodSignature signature) =>
        new(MemberKind.Method, signature.Name, $"public {signature.ReturnType} {signature.Name}({string.Join(", ", signature.Parameters)})", signature, false);

    public static MemberSummary Member(MemberKind kind, string name, bool generated = false) => new(kind, name, $"public {kind} {name}", null, generated);

    public ImmutableArray<string> Assemblies() => [.. Names];

    public ValueTask<ImmutableArray<string>> ManagedAssembliesAsync(CancellationToken ct)
    {
        Listings++;

        return ValueTask.FromResult(Assemblies());
    }

    public ValueTask<ImmutableArray<string>> NamespacesAsync(string assembly, CancellationToken ct) =>
        ValueTask.FromResult<ImmutableArray<string>>([.. Types.Keys.Where(key => key.Assembly == assembly).Select(static key => key.Namespace).Order(StringComparer.Ordinal)]);

    public ValueTask<ImmutableArray<TypeSummary>> TypesAsync(string assembly, string @namespace, bool includeCompilerGenerated, CancellationToken ct) =>
        ValueTask.FromResult<ImmutableArray<TypeSummary>>(
            [.. (Types.GetValueOrDefault((assembly, @namespace)) ?? []).Where(type => includeCompilerGenerated || !type.IsCompilerGenerated)]);

    public ValueTask<ImmutableArray<MemberSummary>> MembersAsync(string assembly, string typeFullName, bool includeCompilerGenerated, CancellationToken ct) =>
        ValueTask.FromResult<ImmutableArray<MemberSummary>>(
            [.. (Members.GetValueOrDefault((assembly, typeFullName)) ?? []).Where(member => includeCompilerGenerated || !member.IsCompilerGenerated)]);

    public ValueTask<TypeSummary?> DescribeTypeAsync(string assembly, string typeFullName, CancellationToken ct) =>
        ValueTask.FromResult(Types.Values.SelectMany(static types => types).FirstOrDefault(type => type.AssemblyName == assembly && type.FullName == typeFullName));

    public ValueTask<ImmutableArray<SearchResult>> SearchAsync(string query, int limit, CancellationToken ct) =>
        ValueTask.FromResult<ImmutableArray<SearchResult>>([.. Found.Take(limit)]);

    public void Invalidate()
    {
    }
}
