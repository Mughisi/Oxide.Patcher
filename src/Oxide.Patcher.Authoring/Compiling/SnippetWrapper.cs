using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Mono.Cecil;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// The C# file that is compiled for a hook: the user's code inside a method that sees what the target method sees.
/// </summary>
/// <remarks>
/// <para>
/// The method belongs to a class that derives from the type of the target, so that members, inherited ones included, bind without <c>this</c>.
/// Nothing derives from a static class; its members come in through <c>using static</c>. The class sits in a namespace inside that of the target,
/// which gives the code the types the game's own code sees and puts the members of a static class in front of them.
/// </para>
/// <para>
/// Each type around a nested target gets a namespace of its own with a <c>using static</c>, the inner types in the inner namespaces, so that a name
/// means the member of the nearest type, as in the game's own code, before it means a type of the target's namespace.
/// </para>
/// <para>
/// The code has a block of its own, so that an unfinished statement at its end cannot take in the generated code that follows.
/// </para>
/// </remarks>
internal sealed partial class SnippetWrapper
{
    /// <summary>
    /// The class around the code.
    /// </summary>
    public const string ClassName = "__Snippet";

    /// <summary>
    /// The method around the code.
    /// </summary>
    public const string MethodName = "__Body";

    /// <summary>
    /// The class whose methods stand for "carry on with the game's code".
    /// </summary>
    public const string MarkerName = "__Marker";

    /// <summary>
    /// The name of each generated namespace around the class.
    /// </summary>
    public const string ScopeName = "__Scope";

    private readonly string _targetType;
    private readonly string _targetMethod;
    private readonly int _firstLine;

    private SnippetWrapper(MethodDefinition method, string text, int scopes, int usingsEnd, int start, int length)
    {
        Text = SourceText.From(text);
        UsingsEnd = usingsEnd;
        Snippet = new TextSpan(start, length);
        MetadataName = (OutermostNamespace(method.DeclaringType) is { Length: > 0 } space ? space + "." : "")
            + string.Concat(Enumerable.Repeat(ScopeName + ".", scopes)) + ClassName;
        ParameterCount = method.Parameters.Count;
        _targetType = CSharpTypeName.Display(method.DeclaringType);
        _targetMethod = _targetType + "." + method.Name;
        _firstLine = Text.Lines.GetLineFromPosition(start).LineNumber;
    }

    /// <summary>
    /// The whole file.
    /// </summary>
    public SourceText Text { get; }

    /// <summary>
    /// Where the user's code stands in <see cref="Text"/>.
    /// </summary>
    public TextSpan Snippet { get; }

    /// <summary>
    /// Where the block around the user's code opens.
    /// </summary>
    public int BlockStart => Snippet.Start - 2;

    /// <summary>
    /// Where the block around the user's code has to close.
    /// </summary>
    public int BlockEnd => Snippet.End + 1;

    /// <summary>
    /// The end of the usings of the request.
    /// </summary>
    public int UsingsEnd { get; }

    /// <summary>
    /// The full name of the generated class.
    /// </summary>
    public string MetadataName { get; }

    /// <summary>
    /// The number of parameters in front of those that stand for locals.
    /// </summary>
    public int ParameterCount { get; }

    /// <summary>
    /// The target's type in the form a user writes it.
    /// </summary>
    public string TargetType => _targetType;

    /// <summary>
    /// Writes the file for a request.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="problems">Receives what makes the request impossible to express in C#.</param>
    /// <returns>The file, or null when there is a problem.</returns>
    public static SnippetWrapper? TryCreate(SnippetRequest request, List<SnippetDiagnostic> problems)
    {
        var method = request.Method;
        if (SnippetRules.RefuseTarget(method) is { } refusal)
        {
            problems.Add(Problem(SnippetCodes.UnsupportedTarget, refusal));

            return null;
        }

        var usings = WriteUsings(request.Usings, problems);
        var parameters = WriteParameters(request, problems);
        var imports = WriteImports(method.DeclaringType, problems);
        var constructor = method.DeclaringType.IsStaticClass() ? "" : WriteConstructor(method.DeclaringType, problems);
        if (problems.Count > 0)
        {
            return null;
        }

        var type = CSharpTypeName.Write(method.DeclaringType)!;
        var space = OutermostNamespace(method.DeclaringType) is { Length: > 0 } name ? CSharpTypeName.Escape(name) + "." : "";
        var isVoid = method.ReturnsVoid();
        var result = isVoid ? "void" : CSharpTypeName.Write(method.ReturnType)!;
        var isStaticClass = method.DeclaringType.IsStaticClass();

        var text = new StringBuilder(usings);
        text.Append("namespace ").Append(space).Append(ScopeName).Append("\n{\n");
        text.AppendJoin($"namespace {ScopeName}\n{{\n", imports.Select(import => $"using static {import};\n"));
        var scopes = Math.Max(1, imports.Count);
        if (isStaticClass)
        {
            text.Append("internal static class ").Append(ClassName).Append("\n{\n");
        }
        else
        {
            text.Append("internal abstract class ").Append(ClassName).Append(" : ").Append(type).Append("\n{\n").Append(constructor);
        }

        text.Append("internal ").Append(method.IsStatic ? "static " : "").Append(result).Append(' ').Append(MethodName)
            .Append('(').Append(parameters).Append(")\n{\n{\n");
        var start = text.Length;
        text.AppendJoin('\n', request.Source.IsDefault ? [] : request.Source);
        var length = text.Length - start;
        text.Append("\n}\n");
        if (request.Mode != CSharpHookMode.ReplaceBody)
        {
            text.Append(isVoid ? $"global::{MarkerName}.Continue();\n" : $"return global::{MarkerName}.Continue<{result}>();\n");
        }

        text.Append("}\n}\n").AppendJoin("", Enumerable.Repeat("}\n", scopes));
        text.Append(CultureInfo.InvariantCulture, $"internal static class {MarkerName}\n{{\n");
        text.Append("internal static void Continue() { }\ninternal static T Continue<T>() => default(T);\ninternal static ref T Variable<T>() => throw null;\n}\n");

        return new SnippetWrapper(method, text.ToString(), scopes, usings.Length, start, length);
    }

    /// <summary>
    /// A diagnostic that belongs to no place in the code.
    /// </summary>
    public static SnippetDiagnostic Problem(string code, string message) => new(1, 1, code, message, true);

    /// <summary>
    /// An error at a position of <see cref="Text"/>; one outside of the user's code is placed at the nearer end of it.
    /// </summary>
    public SnippetDiagnostic At(int position, string code, string message, bool isError = true)
    {
        var place = Text.Lines.GetLinePosition(Math.Clamp(position, Snippet.Start, Snippet.End));

        return new SnippetDiagnostic(place.Line - _firstLine + 1, place.Character + 1, code, message, isError);
    }

    /// <summary>
    /// True when a position of <see cref="Text"/> lies in the user's code or directly behind it.
    /// </summary>
    public bool Contains(int position) => position >= Snippet.Start && position <= Snippet.End;

    /// <summary>
    /// Puts the target's names in place of the generated ones.
    /// </summary>
    public string Clean(string message)
    {
        message = GeneratedMethod().Replace(message, _ => _targetMethod);

        return GeneratedClass().Replace(message, _ => _targetType);
    }

    private static string WriteUsings(ImmutableArray<string> usings, List<SnippetDiagnostic> problems)
    {
        var text = new StringBuilder();
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in usings.IsDefault ? [] : usings)
        {
            var name = entry.Trim();
            if (name.Length == 0 || !written.Add(name))
            {
                continue;
            }

            if (CSharpTypeName.Escape(name) is { } escaped)
            {
                text.Append("using ").Append(escaped).Append(";\n");
            }
            else
            {
                problems.Add(Problem(SnippetCodes.InvalidUsing, $"The using '{name}' is not the name of a namespace. Write only the name, for example System.Linq."));
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// Writes the types whose static members and nested types the code can name directly, those that give way to the others first.
    /// </summary>
    private static List<string> WriteImports(TypeDefinition type, List<SnippetDiagnostic> problems)
    {
        var types = EnclosingTypes.List(type, out var missing);
        if (missing is not null)
        {
            problems.Add(Problem(
                SnippetCodes.UnsupportedTarget,
                $"C# code cannot be compiled for {CSharpTypeName.Display(type)}: the type {missing.FullName}, which a type around it derives from, was not found."));
        }

        if (type.IsStaticClass())
        {
            types.Add(type);
        }

        var imports = new List<string>();
        foreach (var import in types)
        {
            if (CSharpTypeName.Write(import) is { } written)
            {
                imports.Add(written);
            }
            else
            {
                problems.Add(Problem(
                    SnippetCodes.UnsupportedTarget,
                    $"C# code cannot be compiled for {CSharpTypeName.Display(type)}: a type around it has or derives from a type that is not valid in C# ({import.FullName})."));
            }
        }

        return imports;
    }

    private static string WriteParameters(SnippetRequest request, List<SnippetDiagnostic> problems)
    {
        var text = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in request.Method.Parameters)
        {
            // A parameter without a usable name keeps a place in the list; the code cannot refer to it by a name the game does not have.
            var name = parameter.Name;
            if (!SyntaxFacts.IsValidIdentifier(name) || !names.Add(name))
            {
                name = "P_" + parameter.Index.ToString(CultureInfo.InvariantCulture);
                names.Add(name);
            }

            var type = CSharpTypeName.WithoutModifiers(parameter.ParameterType);
            var modifier = "";
            if (type is ByReferenceType reference)
            {
                type = reference.ElementType;
                modifier = parameter.IsReadOnlyReference() ? "in " : "ref ";
            }

            if (CSharpTypeName.Write(type) is { } written)
            {
                text.Add($"{modifier}{written} @{name}");
            }
            else
            {
                problems.Add(Problem(
                    SnippetCodes.UnsupportedTarget,
                    $"The parameter '{parameter.Name}' has a type C# code cannot be compiled for ({parameter.ParameterType.FullName}), such as a pointer."));
            }
        }

        foreach (var local in request.Locals.IsDefault ? [] : request.Locals)
        {
            if (WriteLocal(local, request.Method, names, out var written) is { } problem)
            {
                problems.Add(Problem(SnippetCodes.InvalidLocal, problem));
            }
            else
            {
                text.Add(written);
            }
        }

        return string.Join(", ", text);
    }

    /// <summary>
    /// Writes the parameter for a local.
    /// </summary>
    /// <returns>Null, or why the local cannot be declared.</returns>
    private static string? WriteLocal(SnippetLocal local, MethodDefinition method, HashSet<string> names, out string written)
    {
        written = "";
        if (!SyntaxFacts.IsValidIdentifier(local.Name))
        {
            return $"The local '{local.Name}' has a name that is not valid in C#.";
        }

        if (!names.Add(local.Name))
        {
            return $"The local '{local.Name}' has the name of a parameter or of another local.";
        }

        if (local.Index < 0 || local.Index >= method.Body.Variables.Count)
        {
            return $"The local '{local.Name}' is not in the method: it has no local number {local.Index}.";
        }

        var type = method.Body.Variables[local.Index].VariableType;
        if (local.Field is not null)
        {
            if (CapturedField.Find(type, local.Field) is not { } field)
            {
                return $"The local '{local.Name}' is not in the method: local number {local.Index} has no field '{local.Field}'.";
            }

            type = field.Type;
        }

        if (CSharpTypeName.Write(type) is not { } text)
        {
            return $"The local '{local.Name}' has a type that C# code cannot use ({type.FullName}).";
        }

        written = $"ref {text} @{local.Name}";

        return null;
    }

    /// <summary>
    /// Writes a constructor that calls one of the target type; it only has to compile.
    /// </summary>
    private static string WriteConstructor(TypeDefinition type, List<SnippetDiagnostic> problems)
    {
        var constructors = type.Methods.Where(m => m is { IsConstructor: true, IsStatic: false }).OrderBy(m => m.Parameters.Count).ToList();
        if (constructors.Count == 0 || constructors[0].Parameters.Count == 0)
        {
            return "";
        }

        foreach (var constructor in constructors)
        {
            var arguments = constructor.Parameters.Select(WriteArgument).ToList();
            if (!arguments.Contains(null))
            {
                return $"private {ClassName}() : base({string.Join(", ", arguments)}) {{ }}\n";
            }
        }

        problems.Add(Problem(SnippetCodes.UnsupportedTarget, $"C# code cannot be compiled for {CSharpTypeName.Display(type)}: every constructor of it has a pointer parameter."));

        return "";
    }

    private static string? WriteArgument(ParameterDefinition parameter)
    {
        var type = CSharpTypeName.WithoutModifiers(parameter.ParameterType);
        if (type is not ByReferenceType reference)
        {
            return CSharpTypeName.Write(type) is { } value ? $"default({value})" : null;
        }

        if (CSharpTypeName.Write(reference.ElementType) is not { } element)
        {
            return null;
        }

        var modifier = parameter.IsReadOnlyReference() ? "in" : parameter.IsOut ? "out" : "ref";

        return $"{modifier} global::{MarkerName}.Variable<{element}>()";
    }

    private static string OutermostNamespace(TypeDefinition type)
    {
        while (type.DeclaringType is { } outer)
        {
            type = outer;
        }

        return type.Namespace;
    }

    [GeneratedRegex(@"(?:global::)?(?:[\w@]+\.)*__Snippet\.__Body(?:\((?:[^()]|\([^()]*\))*\))?")]
    private static partial Regex GeneratedMethod();

    [GeneratedRegex(@"(?:global::)?(?:[\w@]+\.)*__Snippet")]
    private static partial Regex GeneratedClass();
}
