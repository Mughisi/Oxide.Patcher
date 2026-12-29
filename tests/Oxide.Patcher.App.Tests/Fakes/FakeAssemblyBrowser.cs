using System.Collections.Concurrent;
using System.Collections.Immutable;
using Oxide.Patcher.Decompile.Browsing;
using Oxide.Patcher.Decompile.Browsing.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IAssemblyBrowser"/> that answers from what a test puts into it, or from a callback that takes over one request (to keep it pending, to
/// fail it). Every request is recorded with the thread it came on.
/// </summary>
internal sealed class FakeAssemblyBrowser : IAssemblyBrowser
{
    public List<string> Names { get; } = [];

    public Dictionary<string, List<string>> Namespaces { get; } = [];

    public Dictionary<(string Assembly, string Namespace), List<TypeSummary>> Types { get; } = [];

    public Dictionary<(string Assembly, string Type), List<MemberSummary>> Members { get; } = [];

    public Func<CancellationToken, ValueTask<ImmutableArray<string>>>? OnManaged { get; set; }

    public Func<string, CancellationToken, ValueTask<ImmutableArray<string>>>? OnNamespaces { get; set; }

    public Func<string, CancellationToken, ValueTask<ImmutableArray<SearchResult>>>? OnSearch { get; set; }

    public Func<string, CancellationToken, ValueTask<TypeSummary?>>? OnDescribe { get; set; }

    public Func<string, CancellationToken, ValueTask<ImmutableArray<MemberSummary>>>? OnMembers { get; set; }

    /// <summary>
    /// The requests in order, for example <c>namespaces Game.dll</c>.
    /// </summary>
    public ConcurrentQueue<(string Request, int Thread)> Calls { get; } = new();

    public int CountOf(string request) => Calls.Count(call => call.Request == request);

    public void Add(string assembly, string @namespace, string type, params MemberSummary[] members)
    {
        if (!Names.Contains(assembly))
        {
            Names.Add(assembly);
            Namespaces[assembly] = [];
        }

        if (!Namespaces[assembly].Contains(@namespace))
        {
            Namespaces[assembly].Add(@namespace);
            Types[(assembly, @namespace)] = [];
        }

        var full = @namespace.Length == 0 ? type : @namespace + "." + type;
        Types[(assembly, @namespace)].Add(Summary(assembly, full, type, @namespace));
        Members[(assembly, full)] = [.. members];
    }

    public static TypeSummary Summary(string assembly, string fullName, string name, string @namespace, bool generated = false) =>
        new(assembly, fullName, name, @namespace, TypeKind.Class, "public class " + name, generated, fullName.Contains('/', StringComparison.Ordinal));

    public static MemberSummary Method(MethodSignature signature, bool generated = false) =>
        new(MemberKind.Method, signature.Name, $"public {signature.ReturnType} {signature.Name}({string.Join(", ", signature.Parameters)})", signature, generated);

    public static MemberSummary Member(MemberKind kind, string name) => new(kind, name, $"public {kind} {name}", null, false);

    public ImmutableArray<string> Assemblies() => [.. Names];

    public ValueTask<ImmutableArray<string>> ManagedAssembliesAsync(CancellationToken ct)
    {
        return Answer("managed", () => OnManaged?.Invoke(ct), () => ValueTask.FromResult(Assemblies()));
    }

    public ValueTask<ImmutableArray<string>> NamespacesAsync(string assembly, CancellationToken ct)
    {
        return Answer(
            $"namespaces {assembly}",
            () => OnNamespaces?.Invoke(assembly, ct),
            () => ValueTask.FromResult<ImmutableArray<string>>([.. Namespaces.GetValueOrDefault(assembly) ?? []]));
    }

    public ValueTask<ImmutableArray<TypeSummary>> TypesAsync(string assembly, string @namespace, bool includeCompilerGenerated, CancellationToken ct)
    {
        Record($"types {assembly} {@namespace}");

        return ValueTask.FromResult<ImmutableArray<TypeSummary>>(
            [.. (Types.GetValueOrDefault((assembly, @namespace)) ?? []).Where(type => includeCompilerGenerated || !type.IsCompilerGenerated)]);
    }

    public ValueTask<ImmutableArray<MemberSummary>> MembersAsync(string assembly, string typeFullName, bool includeCompilerGenerated, CancellationToken ct)
    {
        return Answer(
            $"members {assembly} {typeFullName}",
            () => OnMembers?.Invoke(typeFullName, ct),
            () => ValueTask.FromResult<ImmutableArray<MemberSummary>>(
                [.. (Members.GetValueOrDefault((assembly, typeFullName)) ?? []).Where(member => includeCompilerGenerated || !member.IsCompilerGenerated)]));
    }

    public ValueTask<TypeSummary?> DescribeTypeAsync(string assembly, string typeFullName, CancellationToken ct)
    {
        return Answer(
            $"describe {assembly} {typeFullName}",
            () => OnDescribe?.Invoke(typeFullName, ct),
            () => ValueTask.FromResult(Types.Values.SelectMany(static types => types).FirstOrDefault(type => type.AssemblyName == assembly && type.FullName == typeFullName)));
    }

    public ValueTask<ImmutableArray<SearchResult>> SearchAsync(string query, int limit, CancellationToken ct)
    {
        return Answer($"search {query}", () => OnSearch?.Invoke(query, ct), () => ValueTask.FromResult<ImmutableArray<SearchResult>>([]));
    }

    public void Invalidate()
    {
    }

    private void Record(string request) => Calls.Enqueue((request, Environment.CurrentManagedThreadId));

    // Recorded once the callback has run: a test that sees the request may then change the callbacks and read what this one kept.
    private ValueTask<T> Answer<T>(string request, Func<ValueTask<T>?> callback, Func<ValueTask<T>> otherwise)
    {
        try
        {
            return callback() ?? otherwise();
        }
        finally
        {
            Record(request);
        }
    }
}
