using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Launcher;
using Oxide.Patcher.App.ViewModels.Shell;

namespace Oxide.Patcher.App;

/// <summary>
/// Registers the application layer with a service container.
/// </summary>
public static class AppServiceCollectionExtensions
{
    /// <summary>
    /// Registers the application layer's services as singletons and <see cref="LauncherViewModel"/> as transient. The clipboard registered here cannot copy; the host registers its own.
    /// </summary>
    /// <remarks>
    /// The host provides <see cref="IAppPaths"/>, <see cref="IDialogService"/>, <see cref="IFilePickerService"/>, <see cref="IWindowService"/> and logging, and optionally
    /// <see cref="IClipboardService"/>. A registration the host made before is kept.
    /// </remarks>
    /// <param name="services">The container.</param>
    /// <returns>The same container.</returns>
    public static IServiceCollection AddPatcherApp(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IRecentProjectsStore, RecentProjectsStore>();
        services.TryAddSingleton<IGameAssemblyService, GameAssemblyService>();
        services.TryAddSingleton<IGameCodeService, GameCodeService>();
        services.TryAddSingleton<IMethodPreviewService, MethodPreviewService>();
        services.TryAddSingleton<IPatchRunner, PatchRunner>();
        services.TryAddSingleton<IDocsRunner, DocsRunner>();
        services.TryAddSingleton<IOriginalsRefresher, OriginalsRefresher>();
        services.TryAddSingleton<IUpdateCheckService, UpdateCheckService>();
        services.TryAddSingleton<IReviewCodeService, ReviewCodeService>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IClipboardService, UnavailableClipboardService>();
        services.TryAddTransient<LauncherViewModel>();
        services.TryAddSingleton<IEditorViewModelFactory, EditorViewModelFactory>();

        return services;
    }
}
