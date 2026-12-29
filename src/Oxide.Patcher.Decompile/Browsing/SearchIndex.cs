using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Oxide.Patcher.Decompile.Browsing.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Decompile.Browsing;

/// <summary>
/// The names of the types and members of a game folder and the matching and ranking of a query over them. Filled once; after that it is only
/// read, so any number of searches may run at once. See <see cref="IAssemblyBrowser.SearchAsync"/> for the query forms and the order.
/// </summary>
internal sealed partial class SearchIndex
{
    private const int _exact = 4;
    private const int _prefix = 3;
    private const int _wordStart = 2;
    private const int _substring = 1;
    private const int _cancellationStride = 1024;

    private readonly List<Entry> _entries = [];

    /// <summary>
    /// Adds a type. A nested type is also a member of its <paramref name="owner"/> in the <c>Type::Member</c> form.
    /// </summary>
    public void AddType(Type type, Type? owner, string display) =>
        _entries.Add(new Entry(type, owner, MemberKind.NestedType, type.Name, display, null));

    /// <summary>
    /// Adds a member of <paramref name="owner"/> that is not a type.
    /// </summary>
    public void AddMember(Type owner, MemberKind kind, string name, string display, MethodSignature? signature) =>
        _entries.Add(new Entry(owner, owner, kind, name, display, signature));

    public ImmutableArray<SearchResult> Search(string query, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var (typePart, name) = Split(query);
        if (limit <= 0 || name.Length == 0 || typePart is { Length: 0 })
        {
            return [];
        }

        // The worst of the kept results is at the head of the queue, so it is the one a better match replaces.
        var best = new PriorityQueue<Hit, Hit>(Comparer<Hit>.Create(static (a, b) => Compare(b, a)));
        for (var i = 0; i < _entries.Count; i++)
        {
            if (i % _cancellationStride == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var entry = _entries[i];
            var score = Rank(entry.Name, name);
            if (score == 0)
            {
                continue;
            }

            var typeScore = 0;
            if (typePart is not null)
            {
                typeScore = entry.Owner is null ? 0 : TypeRank(entry.Owner, typePart);
                if (typeScore == 0)
                {
                    continue;
                }
            }

            // The member name decides first; the type name only orders equal member matches.
            var hit = new Hit((score * (_exact + 1)) + typeScore, entry);
            if (best.Count < limit)
            {
                best.Enqueue(hit, hit);
            }
            else
            {
                best.EnqueueDequeue(hit, hit);
            }
        }

        var results = new SearchResult[best.Count];
        for (var i = results.Length - 1; i >= 0; i--)
        {
            var (score, entry) = best.Dequeue();
            results[i] = new SearchResult(entry.Kind, entry.Type.AssemblyName, entry.Type.FullName, entry.Display, entry.Signature, score);
        }

        return [.. results];
    }

    /// <summary>
    /// Splits a query into its type part (null for a plain word) and its name.
    /// </summary>
    private static (string? Type, string Name) Split(string query)
    {
        var text = GenericArguments().Replace(query.Trim(), string.Empty);
        var colons = text.LastIndexOf("::", StringComparison.Ordinal);
        if (colons >= 0)
        {
            return (TypePart(text[..colons]), text[(colons + 2)..].Trim());
        }

        // The names of constructors start with the separator.
        foreach (var constructor in (ReadOnlySpan<string>)[".cctor", ".ctor"])
        {
            if (text.EndsWith(constructor, StringComparison.OrdinalIgnoreCase))
            {
                var type = text[..^constructor.Length].TrimEnd('.');

                return (type.Length == 0 ? null : TypePart(type), constructor);
            }
        }

        var dot = text.LastIndexOf('.');

        return dot < 0 ? (null, text) : (TypePart(text[..dot]), text[(dot + 1)..].Trim());
    }

    private static string TypePart(string text) => text.Trim().Replace('/', '.');

    private static int TypeRank(Type type, string part)
    {
        if (!part.Contains('.', StringComparison.Ordinal))
        {
            return Rank(type.Name, part);
        }

        // A qualified part is matched against the full name: all of it or whole trailing segments rank like an exact name.
        var full = type.DottedName;
        if (full.EndsWith(part, StringComparison.OrdinalIgnoreCase) && (full.Length == part.Length || full[^(part.Length + 1)] == '.'))
        {
            return _exact;
        }

        return full.Contains(part, StringComparison.OrdinalIgnoreCase) ? _substring : 0;
    }

    private static int Rank(string name, string text)
    {
        var at = name.IndexOf(text, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return 0;
        }

        if (at == 0)
        {
            return name.Length == text.Length ? _exact : _prefix;
        }

        for (; at >= 0; at = name.IndexOf(text, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            if (StartsWord(name, at))
            {
                return _wordStart;
            }
        }

        return _substring;
    }

    private static bool StartsWord(string name, int at)
    {
        var previous = name[at - 1];
        var current = name[at];
        if (!char.IsLetterOrDigit(previous))
        {
            return true;
        }

        if (char.IsUpper(current))
        {
            // onHurt, level2Hurt, and the last capital of an acronym: HTTPHurt.
            return !char.IsUpper(previous) || (at + 1 < name.Length && char.IsLower(name[at + 1]));
        }

        return char.IsLetter(current) && char.IsDigit(previous);
    }

    /// <summary>
    /// Negative when <paramref name="a"/> comes before <paramref name="b"/> in the results.
    /// </summary>
    private static int Compare(Hit a, Hit b)
    {
        var order = b.Score.CompareTo(a.Score);
        if (order == 0)
        {
            order = a.Entry.Display.Length.CompareTo(b.Entry.Display.Length);
        }

        if (order == 0)
        {
            order = string.CompareOrdinal(a.Entry.Display, b.Entry.Display);
        }

        if (order == 0)
        {
            order = string.CompareOrdinal(a.Entry.Type.FullName, b.Entry.Type.FullName);
        }

        return order != 0 ? order : string.CompareOrdinal(a.Entry.Type.AssemblyName, b.Entry.Type.AssemblyName);
    }

    [GeneratedRegex(@"`\d+|<[^.:]*>")]
    private static partial Regex GenericArguments();

    /// <summary>
    /// A type the index knows; its members share it.
    /// </summary>
    /// <param name="AssemblyName">The assembly file name as a hook stores it.</param>
    /// <param name="FullName">The Cecil full name.</param>
    /// <param name="Name">The name without namespace, enclosing types and generic arity.</param>
    /// <param name="DottedName">Namespace, enclosing types and name joined by dots, without generic arity.</param>
    internal sealed record Type(string AssemblyName, string FullName, string Name, string DottedName);

    private readonly record struct Entry(Type Type, Type? Owner, MemberKind Kind, string Name, string Display, MethodSignature? Signature);

    private readonly record struct Hit(int Score, Entry Entry);
}
