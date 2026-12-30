using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mono.Cecil;

namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// What C# hooks do not support, beyond what the compiler refuses by itself.
/// </summary>
internal static class SnippetRules
{
    private const string _notSupported = "are not supported in a C# hook.";

    /// <summary>
    /// Why C# code cannot be compiled for a method, or null when it can.
    /// </summary>
    public static string? RefuseTarget(MethodDefinition method)
    {
        var type = method.DeclaringType;
        if (!method.HasBody)
        {
            return $"The method {method.Name} has no code to put a hook in.";
        }

        if (type.IsValueType)
        {
            return $"C# hooks are not supported in a struct ({type.FullName}).";
        }

        if (type.IsInterface)
        {
            return $"C# hooks are not supported in an interface ({type.FullName}).";
        }

        if (type.HasGenericParameters)
        {
            return $"C# hooks are not supported in a generic type ({type.FullName}).";
        }

        if (method.HasGenericParameters)
        {
            return $"C# hooks are not supported in a generic method ({method.Name}).";
        }

        if (CSharpTypeName.Write(type) is null)
        {
            return $"C# hooks are not supported in a type made by the compiler or with a name that is not valid in C# ({type.FullName}).";
        }

        if (method.CallingConvention == MethodCallingConvention.VarArg)
        {
            return "C# hooks are not supported in a method with a variable argument list.";
        }

        var result = CSharpTypeName.WithoutModifiers(method.ReturnType);
        if (result is ByReferenceType)
        {
            return "C# hooks are not supported in a method that returns a reference.";
        }

        return method.ReturnsVoid() || CSharpTypeName.Write(result) is not null
            ? null
            : $"C# hooks are not supported in a method that returns {result.FullName}, such as a pointer.";
    }

    /// <summary>
    /// Finds code that would reach outside of its method: directives, the names of the generated code and a brace that closes the method.
    /// </summary>
    /// <returns>The first such place, or null.</returns>
    public static SnippetFinding? FindEscape(SyntaxNode root, SnippetWrapper wrapper)
    {
        if (root.ContainsDirectives)
        {
            var directive = root.DescendantTrivia(descendIntoTrivia: true).First(trivia => trivia.IsDirective);

            return new SnippetFinding(directive.Span, SnippetCodes.InvalidCode, "Preprocessor directives " + _notSupported);
        }

        if (Block(root, wrapper) is { CloseBraceToken: { IsMissing: false } brace } && wrapper.Contains(brace.SpanStart))
        {
            return new SnippetFinding(brace.Span, SnippetCodes.InvalidCode, "This } has no matching {.");
        }

        var reserved = root.DescendantTokens(wrapper.Snippet).FirstOrDefault(token =>
            token.IsKind(SyntaxKind.IdentifierToken)
            && wrapper.Snippet.Contains(token.Span)
            && token.ValueText is SnippetWrapper.ClassName or SnippetWrapper.MethodName or SnippetWrapper.MarkerName or SnippetWrapper.ScopeName);

        return reserved.IsKind(SyntaxKind.None)
            ? null
            : new SnippetFinding(reserved.Span, SnippetCodes.InvalidCode, $"The name {reserved.ValueText} is reserved for the patcher.");
    }

    /// <summary>
    /// The block around the user's code.
    /// </summary>
    public static BlockSyntax? Block(SyntaxNode root, SnippetWrapper wrapper) => root.FindToken(wrapper.BlockStart).Parent as BlockSyntax;

    /// <summary>
    /// Finds the unsupported constructs that can be told from the text alone.
    /// </summary>
    public static IEnumerable<SnippetFinding> FindUnsupportedSyntax(BlockSyntax block)
    {
        var found = new List<SnippetFinding>();
        foreach (var node in block.DescendantNodes(node => Refuse(node) is null))
        {
            if (Refuse(node) is { } message)
            {
                found.Add(new SnippetFinding(node.Span, SnippetCodes.UnsupportedCode, message));
            }
        }

        return found;
    }

    /// <summary>
    /// Finds each <c>this</c> that still has the type of the generated class where it is used, which the game does not have.
    /// </summary>
    public static IEnumerable<SnippetFinding> FindThisAsItsOwnType(BlockSyntax block, SemanticModel model, INamedTypeSymbol wrapperClass, string targetType)
    {
        foreach (var self in block.DescendantNodes().OfType<ThisExpressionSyntax>())
        {
            ExpressionSyntax expression = self;
            while (expression.Parent is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression })
            {
                expression = (ExpressionSyntax)expression.Parent;
            }

            if (KeepsWrapperType(expression, model, wrapperClass))
            {
                yield return new SnippetFinding(
                    self.Span,
                    SnippetCodes.UnsupportedCode,
                    $"'this' cannot be used here without naming its type. Write ({targetType})this.");
            }
        }
    }

    private static bool KeepsWrapperType(ExpressionSyntax expression, SemanticModel model, INamedTypeSymbol wrapperClass)
    {
        switch (expression.Parent)
        {
            // As the receiver it is only a problem when an extension method infers a type argument from it.
            case MemberAccessExpressionSyntax access when access.Expression == expression:
                return model.GetSymbolInfo(access).Symbol is IMethodSymbol method && method.TypeArguments.Any(type => Mentions(type, wrapperClass));
            case ElementAccessExpressionSyntax element when element.Expression == expression:
            case ConditionalAccessExpressionSyntax conditional when conditional.Expression == expression:
                return false;

            // The generated class and a type deriving from the target are unrelated, so the compiler refuses a conversion the game could make.
            case CastExpressionSyntax or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AsExpression }
                when model.GetTypeInfo((ExpressionSyntax)expression.Parent).Type is { } type:
                return type.TypeKind != TypeKind.Error && !model.Compilation.ClassifyConversion(wrapperClass, type).Exists;

            // The arguments of a call that does not bind keep their own type; the compiler says what is wrong with the call.
            case ArgumentSyntax { Parent: BaseArgumentListSyntax { Parent: { } call } } when model.GetSymbolInfo(call).Symbol is null:
                return false;
            default:
                return model.GetTypeInfo(expression).ConvertedType is { } converted && Mentions(converted, wrapperClass);
        }
    }

    private static bool Mentions(ITypeSymbol type, INamedTypeSymbol wrapperClass) => type switch
    {
        IArrayTypeSymbol array => Mentions(array.ElementType, wrapperClass),
        INamedTypeSymbol named => SymbolEqualityComparer.Default.Equals(named, wrapperClass) || named.TypeArguments.Any(argument => Mentions(argument, wrapperClass)),
        _ => false
    };

    private static string? Refuse(SyntaxNode node) => node switch
    {
        AnonymousFunctionExpressionSyntax => "Lambdas and anonymous methods " + _notSupported,
        LocalFunctionStatementSyntax => "Local functions " + _notSupported,
        QueryExpressionSyntax => "Query expressions " + _notSupported,
        AwaitExpressionSyntax
            or CommonForEachStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword }
            or UsingStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword }
            or LocalDeclarationStatementSyntax { AwaitKeyword.RawKind: (int)SyntaxKind.AwaitKeyword } => "async and await " + _notSupported,
        YieldStatementSyntax => "yield statements " + _notSupported,
        UnsafeStatementSyntax or FixedStatementSyntax or PointerTypeSyntax or FunctionPointerTypeSyntax
            or PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.AddressOfExpression or (int)SyntaxKind.PointerIndirectionExpression } =>
            "Unsafe code and pointers " + _notSupported,
        StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax => "stackalloc expressions " + _notSupported,
        GotoStatementSyntax => "goto statements " + _notSupported,
        BaseExpressionSyntax => "'base' is not supported in a C# hook: it would call the method of the hooked type itself. Call the member without it.",
        _ => null
    };
}
