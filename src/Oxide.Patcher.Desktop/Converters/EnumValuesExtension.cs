namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The values of an enum type, for the items of a choice box: <c>ItemsSource="{conv:EnumValues {x:Type model:OpType}}"</c>.
/// </summary>
/// <param name="enumType">The enum.</param>
[System.Windows.Markup.MarkupExtensionReturnType(typeof(Array))]
internal sealed class EnumValuesExtension(Type enumType) : System.Windows.Markup.MarkupExtension
{
    /// <inheritdoc />
    public override object ProvideValue(IServiceProvider serviceProvider) => Enum.GetValues(enumType);
}
