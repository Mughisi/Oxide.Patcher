namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// A local of a method as its decompiled code shows it: the name, and where in the text it is in scope.
/// </summary>
/// <param name="Index">The number of the local in the original body, the <c>1</c> of <c>l1</c>.</param>
/// <param name="Name">The name the code gives it.</param>
/// <param name="ScopeStartLine">The first line of what it is in scope in, counted from 1: the line of the statement, or the opening brace of the method.</param>
/// <param name="ScopeEndLine">The last line it is in scope on.</param>
/// <param name="ScopeStatement">The keyword of the statement that limits the scope (<c>if</c>, <c>else</c>, <c>for</c>, ...); null when it is the whole method.</param>
public sealed record DecompiledLocal(int Index, string Name, int ScopeStartLine, int ScopeEndLine, string? ScopeStatement);
