namespace Oxide.Patcher.Desktop.Views.Projects;

/// <summary>
/// One project card of the launcher; its data context is a <c>ProjectCardViewModel</c>. All of it is XAML: the card has no logic of its own.
/// </summary>
internal sealed partial class ProjectCardView
{
    /// <summary>
    /// Creates the card.
    /// </summary>
    public ProjectCardView() => InitializeComponent();
}
