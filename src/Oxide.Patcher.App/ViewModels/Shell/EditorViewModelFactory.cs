using Microsoft.Extensions.DependencyInjection;
using Oxide.Patcher.App.Editing;

namespace Oxide.Patcher.App.ViewModels.Shell;

/// <summary>
/// Builds <see cref="EditorViewModel"/>s: the session is the argument, every service the view-model needs (dialogs, file picker, window service, game assemblies,
/// patch runner) comes from the container. The services are resolved when a view-model is made, not when the factory is: the window service depends on the factory
/// and the view-model depends on the window service.
/// </summary>
internal sealed class EditorViewModelFactory(IServiceProvider services) : IEditorViewModelFactory
{
    /// <inheritdoc />
    public EditorViewModel Create(ProjectSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        return ActivatorUtilities.CreateInstance<EditorViewModel>(services, session);
    }
}
