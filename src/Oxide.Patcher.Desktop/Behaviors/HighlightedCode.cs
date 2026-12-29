using System.Windows;
using System.Windows.Controls;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Highlighting;
using Oxide.Patcher.Desktop.Themes;

namespace Oxide.Patcher.Desktop.Behaviors;

/// <summary>
/// One line of C# in a <see cref="TextBlock"/>, coloured like the code views: <c>behaviors:HighlightedCode.Text="{Binding ...}"</c> in place of <see cref="TextBlock.Text"/>. The text block
/// wraps and copies as usual, and its <see cref="TextBlock.Text"/> is the line.
/// </summary>
internal static class HighlightedCode
{
    /// <summary>
    /// The line of code to show.
    /// </summary>
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached("Text", typeof(string), typeof(HighlightedCode), new PropertyMetadata(null, OnTextChanged));

    // The definition of one text block: making it reads the rules of the language, which the next line does not have to do again.
    private static readonly DependencyProperty _definitionProperty =
        DependencyProperty.RegisterAttached("Definition", typeof(IHighlightingDefinition), typeof(HighlightedCode));

    /// <summary>
    /// The value of <see cref="TextProperty"/>.
    /// </summary>
    /// <param name="block">The text block.</param>
    public static string? GetText(TextBlock block) => (string?)block.GetValue(TextProperty);

    /// <summary>
    /// Sets <see cref="TextProperty"/>.
    /// </summary>
    /// <param name="block">The text block.</param>
    /// <param name="value">The line.</param>
    public static void SetText(TextBlock block, string? value) => block.SetValue(TextProperty, value);

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock block)
        {
            return;
        }

        block.Inlines.Clear();
        if (e.NewValue is not string { Length: > 0 } text)
        {
            return;
        }

        if (block.IsLoaded)
        {
            Fill(block, text);
        }
        else
        {
            // The colours are the theme's, which the block sees only once it is in the tree.
            block.Inlines.Add(text);
            block.Loaded -= OnLoaded;
            block.Loaded += OnLoaded;
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        var block = (TextBlock)sender;
        block.Loaded -= OnLoaded;
        if (GetText(block) is { Length: > 0 } text)
        {
            block.Inlines.Clear();
            Fill(block, text);
        }
    }

    private static void Fill(TextBlock block, string text)
    {
        if (block.GetValue(_definitionProperty) is not IHighlightingDefinition definition)
        {
            definition = CodeHighlighting.Create(block);
            block.SetValue(_definitionProperty, definition);
        }

        var document = new TextDocument(text);
        using var highlighter = new DocumentHighlighter(document, definition);
        block.Inlines.AddRange(highlighter.HighlightLine(1).ToRichText().CreateRuns());
    }
}
