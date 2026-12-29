using System.Windows;
using System.Windows.Controls;

namespace Oxide.Patcher.Desktop.Views;

/// <summary>
/// Picks the view of the content of a tab by the type of its editor view-model: the <see cref="DataTemplate"/> without a key whose <c>DataType</c> is that type (or the nearest base
/// type) in the resources of the element that shows it; the <see cref="Fallback"/> when there is none. The templates live in <c>EditorTabTemplates.xaml</c>.
/// </summary>
internal sealed class EditorTabTemplateSelector : DataTemplateSelector
{
    /// <summary>
    /// The template for a content that no template is written for.
    /// </summary>
    public DataTemplate? Fallback { get; set; }

    /// <inheritdoc />
    public override DataTemplate? SelectTemplate(object? item, DependencyObject container)
    {
        if (item is not null && container is FrameworkElement element)
        {
            for (var type = item.GetType(); type is not null && type != typeof(object); type = type.BaseType)
            {
                if (element.TryFindResource(new DataTemplateKey(type)) is DataTemplate template)
                {
                    return template;
                }
            }
        }

        return Fallback;
    }
}
