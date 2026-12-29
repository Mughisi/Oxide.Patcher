using System.Collections.Immutable;
using Oxide.Patcher.Diagnostics;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// The result of parsing an argument string.
/// </summary>
/// <param name="Expressions">The arguments, in order; empty when there are none or when <paramref name="Errors"/> is not.</param>
/// <param name="Errors">What is wrong with the string; empty when it is valid.</param>
/// <param name="Return">The return mapping, or null when there is none (or when <paramref name="Errors"/> is not empty).</param>
public sealed record ParseResult(ImmutableArray<ArgumentExpression> Expressions, ImmutableArray<Diagnostic> Errors, ReturnMapping? Return = null);
