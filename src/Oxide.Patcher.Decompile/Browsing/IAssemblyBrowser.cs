using System.Collections.Immutable;
using Oxide.Patcher.Decompile.Browsing.Models;

namespace Oxide.Patcher.Decompile.Browsing;

/// <summary>
/// The namespaces, types and members of the assemblies of one game folder, and a search over them. An assembly or type that does not exist
/// (or a file that is no .NET assembly) gives an empty answer, not an exception. Every asynchronous call throws
/// <see cref="OperationCanceledException"/> when its token is cancelled.
/// </summary>
public interface IAssemblyBrowser
{
    /// <summary>
    /// The assembly file names of the folder's root, as a hook stores them, sorted; a <c>X_Original.dll</c> is listed as <c>X.dll</c>. Reads no file.
    /// </summary>
    /// <returns>The names; a file that turns out to be no .NET assembly has no namespaces.</returns>
    ImmutableArray<string> Assemblies();

    /// <summary>
    /// The names of <see cref="Assemblies"/> whose file is a .NET assembly; only the headers of the files are read, off the caller's thread.
    /// </summary>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The names, sorted; a file that cannot be read is left out.</returns>
    ValueTask<ImmutableArray<string>> ManagedAssembliesAsync(CancellationToken ct);

    /// <summary>
    /// The namespaces that have at least one type that is not compiler-generated, sorted; the global namespace is the empty string and comes first.
    /// </summary>
    /// <param name="assembly">The assembly file name.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The namespaces.</returns>
    ValueTask<ImmutableArray<string>> NamespacesAsync(string assembly, CancellationToken ct);

    /// <summary>
    /// The top-level types of one namespace, sorted by name. Nested types are members of their type.
    /// </summary>
    /// <param name="assembly">The assembly file name.</param>
    /// <param name="namespace">The namespace; empty for the global one.</param>
    /// <param name="includeCompilerGenerated">Also list the types the compiler made.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The types.</returns>
    ValueTask<ImmutableArray<TypeSummary>> TypesAsync(string assembly, string @namespace, bool includeCompilerGenerated, CancellationToken ct);

    /// <summary>
    /// The members a type declares (not the inherited ones), grouped by kind and sorted by name.
    /// </summary>
    /// <param name="assembly">The assembly file name.</param>
    /// <param name="typeFullName">The Cecil full name of the type.</param>
    /// <param name="includeCompilerGenerated">Also list the members the compiler made.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The members.</returns>
    ValueTask<ImmutableArray<MemberSummary>> MembersAsync(string assembly, string typeFullName, bool includeCompilerGenerated, CancellationToken ct);

    /// <summary>
    /// Describes one type.
    /// </summary>
    /// <param name="assembly">The assembly file name; a type the assembly forwards is described where it is defined.</param>
    /// <param name="typeFullName">The Cecil full name of the type.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The type, or null when there is none.</returns>
    ValueTask<TypeSummary?> DescribeTypeAsync(string assembly, string typeFullName, CancellationToken ct);

    /// <summary>
    /// Searches the types and members of every assembly, ignoring case and leaving out what the compiler made. A plain word matches type and
    /// member names; <c>Type::Member</c> or <c>Type.Member</c> matches members (nested types included) of the types whose name matches.
    /// A name equal to the word ranks first, then a name starting with it, then one with a word starting with it, then one containing it;
    /// equal ranks are ordered by the shorter display line, then ordinally.
    /// </summary>
    /// <param name="query">What to look for; an empty query finds nothing.</param>
    /// <param name="limit">The largest number of results.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>The best results, best first.</returns>
    ValueTask<ImmutableArray<SearchResult>> SearchAsync(string query, int limit, CancellationToken ct);

    /// <summary>
    /// Tells the browser that the game files changed: the next request reads them again.
    /// </summary>
    void Invalidate();
}
