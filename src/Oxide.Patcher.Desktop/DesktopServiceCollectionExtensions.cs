using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.Desktop.Logging;
using Oxide.Patcher.Desktop.Services;

namespace Oxide.Patcher.Desktop;

/// <summary>
/// Registers what only the desktop application has: the WPF implementations of the view services, the windows and the startup and error handling.
/// </summary>
internal static class DesktopServiceCollectionExtensions
{
    /// <summary>
    /// Registers the dialog, file picker and window services, the launcher window and the startup coordinator. A registration made before is kept (<c>TryAdd</c>), so a test can
    /// replace a service. The log file provider is read from the container (see <see cref="UnhandledExceptionHandler"/>), so register it before or leave the dialog's log path blank.
    /// </summary>
    /// <param name="services">The container.</param>
    /// <param name="dispatcher">The dispatcher of the UI thread, for <see cref="MainThread"/>.</param>
    /// <returns>The same container.</returns>
    public static IServiceCollection AddDesktopShell(this IServiceCollection services, Dispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dispatcher);

        services.TryAddSingleton(new MainThread(dispatcher));
        services.TryAddSingleton<IActiveWindowProvider, ApplicationActiveWindowProvider>();
        services.TryAddSingleton<IAppLifetime, WpfAppLifetime>();
        services.TryAddSingleton<IDialogService, WpfDialogService>();
        services.TryAddSingleton<IFilePickerService, WpfFilePickerService>();
        services.TryAddSingleton<IWindowService, WpfWindowService>();
        services.TryAddTransient<LauncherWindow>();
        services.TryAddTransient<StartupCoordinator>();
        services.TryAddSingleton(static provider => new UnhandledExceptionHandler(
            provider.GetRequiredService<ILoggerFactory>().CreateLogger("Oxide.Patcher.Unhandled"),
            provider.GetRequiredService<IDialogService>(),
            () => provider.GetService<RollingFileLoggerProvider>()?.CurrentFilePath ?? string.Empty));

        return services;
    }
}
