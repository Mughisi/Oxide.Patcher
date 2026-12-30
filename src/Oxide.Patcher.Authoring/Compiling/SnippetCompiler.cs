using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Authoring.References;

namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// Compiles the C# code of hooks against the assemblies of a game.
/// </summary>
/// <remarks>
/// The same request always gives the same code. Whatever is wrong with the user's code or the target method comes back as a diagnostic.
/// </remarks>
public sealed class SnippetCompiler
{
    private const string _assemblyName = "__Snippet";
    private const string _notAllPathsReturn = "CS0161";
    private const string _refStructAsTypeArgument = "CS9244";

    private static readonly CSharpParseOptions _parseOptions = new(LanguageVersion.Latest, DocumentationMode.None);

    // CS8632: a nullable annotation on a reference type has no effect here, and the code cannot turn the context on.
    private static readonly CSharpCompilationOptions _options = new(
        OutputKind.DynamicallyLinkedLibrary,
        optimizationLevel: OptimizationLevel.Release,
        deterministic: true,
        nullableContextOptions: NullableContextOptions.Disable,
        specificDiagnosticOptions: [KeyValuePair.Create("CS8632", ReportDiagnostic.Suppress)]);

    private readonly SnippetReferences _references;

    /// <summary>
    /// Creates a compiler for one game assembly.
    /// </summary>
    /// <param name="references">The publicized copy of the game assembly and the assemblies it refers to.</param>
    public SnippetCompiler(SnippetReferences references)
    {
        ArgumentNullException.ThrowIfNull(references);

        _references = references;
    }

    /// <summary>
    /// Compiles the code of a hook.
    /// </summary>
    /// <param name="request">The code and the method it goes into.</param>
    /// <returns>The compiled code, or the errors that prevent it.</returns>
    public CompiledSnippet Compile(SnippetRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var problems = new List<SnippetDiagnostic>();
        if (SnippetWrapper.TryCreate(request, problems) is not { } wrapper)
        {
            return Failed(problems);
        }

        var tree = CSharpSyntaxTree.ParseText(wrapper.Text, _parseOptions);
        var root = tree.GetRoot();
        if (SnippetRules.FindEscape(root, wrapper) is { } escape)
        {
            return Failed([At(wrapper, escape)]);
        }

        var syntaxErrors = tree.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToList();
        if (SnippetRules.Block(root, wrapper) is not { } block || (syntaxErrors.Count == 0 && block.CloseBraceToken.SpanStart != wrapper.BlockEnd))
        {
            return Failed([wrapper.At(wrapper.Snippet.End, SnippetCodes.InvalidCode, "The code is not complete.")]);
        }

        var findings = SnippetRules.FindUnsupportedSyntax(block).ToList();
        if (syntaxErrors.Count > 0)
        {
            return Failed([
                .. findings.Select(finding => At(wrapper, finding)),
                .. syntaxErrors.Where(error => !Overlaps(findings, error)).Select(error => wrapper.At(error.Location.SourceSpan.Start, error.Id, Message(wrapper, error)))
            ]);
        }

        var compilation = CSharpCompilation.Create(_assemblyName, [tree], _references.All, _options);
        var model = compilation.GetSemanticModel(tree);
        if (!request.Method.IsStatic && compilation.GetTypeByMetadataName(wrapper.MetadataName) is { } wrapperClass)
        {
            findings.AddRange(SnippetRules.FindThisAsItsOwnType(block, model, wrapperClass, wrapper.TargetType));
        }

        findings.AddRange(CallerArguments.Find(block, model));

        var usedLocals = UsedLocals(request, wrapper, block, model);
        var diagnostics = findings.Select(finding => At(wrapper, finding))
            .Concat(compilation.GetDiagnostics().Where(diagnostic => !Overlaps(findings, diagnostic)).Select(diagnostic => Translate(wrapper, root, diagnostic, findings.Count > 0)).OfType<SnippetDiagnostic>())
            .ToList();
        if (diagnostics.Exists(diagnostic => diagnostic.IsError))
        {
            return Failed(diagnostics, usedLocals);
        }

        return Emit(request, wrapper, root, compilation, diagnostics, usedLocals);
    }

    private static CompiledSnippet Emit(
        SnippetRequest request,
        SnippetWrapper wrapper,
        SyntaxNode root,
        CSharpCompilation compilation,
        List<SnippetDiagnostic> diagnostics,
        ImmutableArray<string> usedLocals)
    {
        var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        if (!emitted.Success)
        {
            diagnostics.AddRange(emitted.Diagnostics
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(diagnostic => Translate(wrapper, root, diagnostic, false))
                .OfType<SnippetDiagnostic>());

            return Failed(diagnostics, usedLocals);
        }

        image.Position = 0;
        var assembly = AssemblyDefinition.ReadAssembly(image, new ReaderParameters { AssemblyResolver = request.Method.Module.AssemblyResolver });
        var body = Body(assembly, wrapper);
        if (OutsideCode.Find(body) is { } outside)
        {
            assembly.Dispose();
            diagnostics.Add(wrapper.At(Locate(compilation, wrapper, outside.Offset), SnippetCodes.UnsupportedCode, outside.Message));

            return Failed(diagnostics, usedLocals);
        }

        return new CompiledSnippet(assembly, body, Ordered(diagnostics), usedLocals);
    }

    private static MethodDefinition Body(AssemblyDefinition assembly, SnippetWrapper wrapper) =>
        assembly.MainModule.GetType(wrapper.MetadataName).Methods.Single(method => method.Name == SnippetWrapper.MethodName);

    /// <summary>
    /// The position of the statement an instruction belongs to. The compiled code has no debug information, so this compiles once more with it.
    /// </summary>
    private static int Locate(CSharpCompilation compilation, SnippetWrapper wrapper, int offset)
    {
        using var image = new MemoryStream();
        using var symbols = new MemoryStream();
        if (!compilation.Emit(image, symbols, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb)).Success)
        {
            return wrapper.Snippet.Start;
        }

        image.Position = 0;
        symbols.Position = 0;
        using var assembly = AssemblyDefinition.ReadAssembly(
            image,
            new ReaderParameters { ReadSymbols = true, SymbolStream = symbols, SymbolReaderProvider = new PortablePdbReaderProvider() });
        var point = Body(assembly, wrapper).DebugInformation.SequencePoints.LastOrDefault(candidate => !candidate.IsHidden && candidate.Offset <= offset);

        return point is null ? wrapper.Snippet.Start : wrapper.Text.Lines[point.StartLine - 1].Start + point.StartColumn - 1;
    }

    /// <summary>
    /// Turns a message of the compiler into one about the user's code.
    /// </summary>
    /// <returns>The message, or null when it says nothing to the user.</returns>
    private static SnippetDiagnostic? Translate(SnippetWrapper wrapper, SyntaxNode root, Diagnostic diagnostic, bool hasFindings)
    {
        var isError = diagnostic.Severity == DiagnosticSeverity.Error;
        if (!isError && diagnostic.Severity != DiagnosticSeverity.Warning)
        {
            return null;
        }

        var message = Message(wrapper, diagnostic);
        var span = diagnostic.Location.SourceSpan;
        if (diagnostic.Location.IsInSource && wrapper.Contains(span.Start))
        {
            return wrapper.At(span.Start, diagnostic.Id, message, isError);
        }

        // An unsupported construct can make the generated code around it wrong as well; the construct is what the user has to change.
        if (!isError || (hasFindings && diagnostic.Location.IsInSource))
        {
            return null;
        }

        if (diagnostic.Id == _notAllPathsReturn)
        {
            return wrapper.At(wrapper.Snippet.End, diagnostic.Id, "Not all code paths return a value.");
        }

        if (diagnostic.Location.IsInSource && span.Start < wrapper.UsingsEnd && root.FindNode(span).FirstAncestorOrSelf<UsingDirectiveSyntax>() is { Name: { } name })
        {
            return SnippetWrapper.Problem(diagnostic.Id, $"The using '{name.ToString().Replace("@", "", StringComparison.Ordinal)}' cannot be used: {message}");
        }

        if (diagnostic.Id == _refStructAsTypeArgument)
        {
            message = "It returns a ref struct such as Span, or a constructor of its type takes a reference to one.";
        }

        return SnippetWrapper.Problem(diagnostic.Id, $"C# code cannot be compiled for this method: {message}");
    }

    private static string Message(SnippetWrapper wrapper, Diagnostic diagnostic) => wrapper.Clean(diagnostic.GetMessage(CultureInfo.InvariantCulture));

    private static SnippetDiagnostic At(SnippetWrapper wrapper, SnippetFinding finding) => wrapper.At(finding.Span.Start, finding.Code, finding.Message);

    private static bool Overlaps(List<SnippetFinding> findings, Diagnostic diagnostic) =>
        diagnostic.Location.IsInSource && findings.Exists(finding => finding.Span.OverlapsWith(diagnostic.Location.SourceSpan));

    private static ImmutableArray<string> UsedLocals(SnippetRequest request, SnippetWrapper wrapper, BlockSyntax block, SemanticModel model)
    {
        if (request.Locals.IsDefaultOrEmpty)
        {
            return [];
        }

        var used = new HashSet<int>();
        foreach (var name in block.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var info = model.GetSymbolInfo(name);
            foreach (var symbol in info.Symbol is { } bound ? [bound] : info.CandidateSymbols)
            {
                if (symbol is IParameterSymbol { ContainingSymbol.Name: SnippetWrapper.MethodName } parameter)
                {
                    used.Add(parameter.Ordinal - wrapper.ParameterCount);
                }
            }
        }

        return [.. request.Locals.Where((_, index) => used.Contains(index)).Select(local => local.Name)];
    }

    private static CompiledSnippet Failed(List<SnippetDiagnostic> diagnostics, ImmutableArray<string> usedLocals = default) =>
        new(null, null, Ordered(diagnostics), usedLocals.IsDefault ? [] : usedLocals);

    private static ImmutableArray<SnippetDiagnostic> Ordered(List<SnippetDiagnostic> diagnostics) =>
        [.. diagnostics.Distinct().OrderBy(diagnostic => diagnostic.Line).ThenBy(diagnostic => diagnostic.Column)];
}
