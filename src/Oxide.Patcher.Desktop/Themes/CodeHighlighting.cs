using System.Windows;
using System.Windows.Media;
using System.Xml;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace Oxide.Patcher.Desktop.Themes;

/// <summary>
/// The C# highlighting of the code views: the rules of AvalonEdit's built-in definition with the colours of the dark theme. The built-in definition is shared by the whole process and has
/// the colours of a light theme, so it is never touched: every call reads the rules again and colours the copy.
/// </summary>
public static class CodeHighlighting
{
    private const string _comment = "Brush.Code.Comment";
    private const string _keyword = "Brush.Code.Keyword";
    private const string _method = "Brush.Code.Method";
    private const string _number = "Brush.Code.Number";
    private const string _preprocessor = "Brush.Code.Preprocessor";
    private const string _string = "Brush.Code.String";
    private const string _text = "Brush.Text";
    private const string _type = "Brush.Code.Type";
    private const string _warning = "Brush.Warning";

    /// <summary>
    /// The keys of the theme brushes the definition takes its colours from.
    /// </summary>
    public static IReadOnlyList<string> BrushKeys { get; } = [_comment, _keyword, _method, _number, _preprocessor, _string, _text, _type, _warning];

    /// <summary>
    /// Makes a definition of its own, coloured with the theme brushes that <paramref name="element"/> sees.
    /// </summary>
    /// <param name="element">An element that has the theme dictionary in its resources (its own, its window's or the application's).</param>
    /// <returns>The definition.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="element"/> is null.</exception>
    /// <exception cref="ResourceReferenceKeyNotFoundException">The theme dictionary is not there.</exception>
    public static IHighlightingDefinition Create(FrameworkElement element)
    {
        ArgumentNullException.ThrowIfNull(element);

        var brushes = BrushKeys.ToDictionary(static key => key, key => (HighlightingBrush)new SimpleHighlightingBrush(((SolidColorBrush)element.FindResource(key)).Color));

        // The C# rules take in those of the documentation comments. They are read again too: the shared ones would bring their light-theme colours along.
        var documentation = Load("XmlDoc.xshd", HighlightingManager.Instance);
        var definition = Load("CSharp-Mode.xshd", new Resolver(documentation));
        var done = new HashSet<HighlightingRuleSet>();
        foreach (var part in new[] { documentation, definition })
        {
            foreach (var colour in part.NamedHighlightingColors)
            {
                Recolour(colour, brushes);
            }

            Recolour(part.MainRuleSet, brushes, done);
        }

        return definition;
    }

    private static IHighlightingDefinition Load(string resource, IHighlightingDefinitionReferenceResolver resolver)
    {
        var name = "ICSharpCode.AvalonEdit.Highlighting.Resources." + resource;
        using var stream = typeof(HighlightingManager).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"AvalonEdit has no resource {name}.");
        using var reader = XmlReader.Create(stream);

        return HighlightingLoader.Load(reader, resolver);
    }

    // The colours a rule set uses without a name (the TODO of a comment) are only reachable through its rules.
    private static void Recolour(HighlightingRuleSet? rules, Dictionary<string, HighlightingBrush> brushes, HashSet<HighlightingRuleSet> done)
    {
        if (rules is null || !done.Add(rules))
        {
            return;
        }

        foreach (var rule in rules.Rules)
        {
            Recolour(rule.Color, brushes);
        }

        foreach (var span in rules.Spans)
        {
            Recolour(span.StartColor, brushes);
            Recolour(span.SpanColor, brushes);
            Recolour(span.EndColor, brushes);
            Recolour(span.RuleSet, brushes, done);
        }
    }

    private static void Recolour(HighlightingColor? colour, Dictionary<string, HighlightingBrush> brushes)
    {
        if (colour is null || (colour.Name is null && colour.Foreground is null))
        {
            return;
        }

        colour.Foreground = brushes[KeyOf(colour.Name)];
        colour.Background = null;
        colour.FontWeight = null;
    }

    private static string KeyOf(string? name) => name switch
    {
        // Without a name: TODO, HACK and the like in a comment.
        null => _warning,
        "Comment" or "DocComment" or "XmlString" or "XmlPunctuation" or "KnownDocTags" => _comment,
        "String" or "Char" => _string,
        "NumberLiteral" => _number,
        "Preprocessor" => _preprocessor,
        "ValueTypeKeywords" or "ReferenceTypeKeywords" => _type,
        "MethodCall" => _method,
        "Punctuation" or "StringInterpolation" => _text,

        // Every other group is one of keywords (modifiers, exceptions, true and false, and so on).
        _ => _keyword,
    };

    private sealed class Resolver(IHighlightingDefinition documentation) : IHighlightingDefinitionReferenceResolver
    {
        public IHighlightingDefinition? GetDefinition(string name) => name == documentation.Name ? documentation : null;
    }
}
