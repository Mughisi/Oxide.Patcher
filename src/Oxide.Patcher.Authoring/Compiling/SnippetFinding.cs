using Microsoft.CodeAnalysis.Text;

namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// A part of the user's code that breaks a rule of <see cref="SnippetRules"/>.
/// </summary>
/// <param name="Span">Where it stands in the compiled file.</param>
/// <param name="Code">One of <see cref="SnippetCodes"/>.</param>
/// <param name="Message">What is wrong.</param>
internal sealed record SnippetFinding(TextSpan Span, string Code, string Message);
