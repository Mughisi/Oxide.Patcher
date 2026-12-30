using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// Finds arguments the compiler fills in with the name, file or line of the caller, which would be those of the generated code.
/// </summary>
/// <remarks>
/// <c>CallerArgumentExpression</c> is left alone: it gives the text of another argument, which is the user's own.
/// </remarks>
internal static class CallerArguments
{
    /// <summary>
    /// Finds each call, object creation, indexer or loop that leaves such an argument out.
    /// </summary>
    public static IEnumerable<SnippetFinding> Find(BlockSyntax block, SemanticModel model)
    {
        if (model.GetOperation(block) is { } code)
        {
            var omitted = code.Descendants().OfType<IArgumentOperation>()
                .Where(argument => argument is { ArgumentKind: ArgumentKind.DefaultValue, Parameter: { } parameter } && IsFilledFromCaller(parameter))
                .GroupBy(argument => argument.Syntax, argument => argument.Parameter!.Name);
            foreach (var call in omitted)
            {
                yield return Finding(Place(call.Key), call.Distinct(StringComparer.Ordinal), "Pass a value for it in the code");
            }
        }

        // The call a loop makes to an extension method has no argument list to write the value in.
        foreach (var loop in block.DescendantNodes().OfType<CommonForEachStatementSyntax>())
        {
            var filled = model.GetForEachStatementInfo(loop).GetEnumeratorMethod?.Parameters.Where(IsFilledFromCaller).Select(parameter => parameter.Name).ToList();
            if (filled is { Count: > 0 })
            {
                yield return Finding(loop.ForEachKeyword.Span, filled, "Call GetEnumerator in the code and pass a value for it");
            }
        }
    }

    private static SnippetFinding Finding(TextSpan span, IEnumerable<string> names, string advice) => new(
        span,
        SnippetCodes.UnsupportedCode,
        $"The compiler fills in {string.Join(" and ", names.Select(name => $"'{name}'"))} from the place of the call, which is not known in a C# hook. {advice}.");

    private static bool IsFilledFromCaller(IParameterSymbol parameter) => parameter.GetAttributes().Any(attribute =>
        attribute.AttributeClass is { Name: "CallerMemberNameAttribute" or "CallerLineNumberAttribute" or "CallerFilePathAttribute" } type
        && type.ContainingNamespace.ToDisplayString() == "System.Runtime.CompilerServices");

    /// <summary>
    /// The part of a call to point at. It leaves out the arguments, which can have errors of their own.
    /// </summary>
    private static TextSpan Place(SyntaxNode call) => call switch
    {
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } => access.Name.Span,
        InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax binding } => binding.Name.Span,
        InvocationExpressionSyntax invocation => invocation.Expression.Span,
        ElementAccessExpressionSyntax element => element.ArgumentList.OpenBracketToken.Span,
        _ => call.GetFirstToken().Span
    };
}
