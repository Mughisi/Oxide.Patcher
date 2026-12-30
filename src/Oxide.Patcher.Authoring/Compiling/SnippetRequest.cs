using System.Collections.Immutable;
using Mono.Cecil;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// The C# code of a hook and the method it is compiled for.
/// </summary>
/// <param name="Method">The method of the game the code goes into.</param>
/// <param name="Mode">Where in the method the code goes.</param>
/// <param name="Source">The code, one entry per line.</param>
/// <param name="Usings">Namespaces the code is compiled with; the namespace of the method's type needs no entry.</param>
/// <param name="Locals">The locals of the method the code can name.</param>
public sealed record SnippetRequest(
    MethodDefinition Method,
    CSharpHookMode Mode,
    ImmutableArray<string> Source,
    ImmutableArray<string> Usings,
    ImmutableArray<SnippetLocal> Locals);
