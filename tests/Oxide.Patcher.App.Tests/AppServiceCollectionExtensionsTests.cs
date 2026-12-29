using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Launcher;
using Oxide.Patcher.App.ViewModels.Shell;
using Xunit;

namespace Oxide.Patcher.App;

public sealed class AppServiceCollectionExtensionsTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void AddPatcherApp_registers_the_services_as_singletons_and_the_host_supplies_logging_and_the_view_services()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IAppPaths>(new FakeAppPaths(_temp.Path));
        builder.Services.AddPatcherApp();

        using var host = builder.Build();

        Assert.IsType<RecentProjectsStore>(host.Services.GetRequiredService<IRecentProjectsStore>());
        Assert.IsType<GameAssemblyService>(host.Services.GetRequiredService<IGameAssemblyService>());
        Assert.IsType<GameCodeService>(host.Services.GetRequiredService<IGameCodeService>());
        Assert.Same(host.Services.GetRequiredService<IGameCodeService>(), host.Services.GetRequiredService<IGameCodeService>());
        Assert.IsType<MethodPreviewService>(host.Services.GetRequiredService<IMethodPreviewService>());
        Assert.Same(host.Services.GetRequiredService<IMethodPreviewService>(), host.Services.GetRequiredService<IMethodPreviewService>());
        Assert.IsType<PatchRunner>(host.Services.GetRequiredService<IPatchRunner>());
        Assert.IsType<DocsRunner>(host.Services.GetRequiredService<IDocsRunner>());
        Assert.Same(host.Services.GetRequiredService<IDocsRunner>(), host.Services.GetRequiredService<IDocsRunner>());
        Assert.IsType<OriginalsRefresher>(host.Services.GetRequiredService<IOriginalsRefresher>());
        Assert.Same(host.Services.GetRequiredService<IOriginalsRefresher>(), host.Services.GetRequiredService<IOriginalsRefresher>());
        Assert.IsType<UpdateCheckService>(host.Services.GetRequiredService<IUpdateCheckService>());
        Assert.Same(host.Services.GetRequiredService<IUpdateCheckService>(), host.Services.GetRequiredService<IUpdateCheckService>());
        Assert.IsType<ReviewCodeService>(host.Services.GetRequiredService<IReviewCodeService>());
        Assert.Same(host.Services.GetRequiredService<IReviewCodeService>(), host.Services.GetRequiredService<IReviewCodeService>());
        Assert.Same(host.Services.GetRequiredService<IRecentProjectsStore>(), host.Services.GetRequiredService<IRecentProjectsStore>());
        Assert.Same(host.Services.GetRequiredService<IGameAssemblyService>(), host.Services.GetRequiredService<IGameAssemblyService>());
        Assert.Same(host.Services.GetRequiredService<IPatchRunner>(), host.Services.GetRequiredService<IPatchRunner>());
    }

    [Fact]
    public void The_launcher_view_model_is_registered_transient_with_the_system_clock()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAppPaths>(new FakeAppPaths(_temp.Path));
        services.AddSingleton<IDialogService>(new FakeDialogService());
        services.AddSingleton<IFilePickerService>(new FakeFilePickerService());
        services.AddSingleton<IWindowService>(new FakeWindowService());
        services.AddPatcherApp();

        using var provider = services.BuildServiceProvider();

        Assert.Same(TimeProvider.System, provider.GetRequiredService<TimeProvider>());
        Assert.NotSame(provider.GetRequiredService<LauncherViewModel>(), provider.GetRequiredService<LauncherViewModel>());
    }

    [Fact]
    public async Task The_editor_factory_builds_a_new_view_model_per_session_from_the_container()
    {
        var windows = new FakeWindowService();
        var services = new ServiceCollection();
        services.AddSingleton<IAppPaths>(new FakeAppPaths(_temp.Path));
        services.AddSingleton<IDialogService>(new FakeDialogService());
        services.AddSingleton<IFilePickerService>(new FakeFilePickerService());
        services.AddSingleton<IWindowService>(windows);
        services.AddSingleton<IGameAssemblyService>(new FakeGameAssemblyService());
        services.AddSingleton<IPatchRunner>(new FakePatchRunner());
        services.AddSingleton<IUpdateCheckService>(new FakeUpdateCheckService());
        services.AddSingleton<IDocsRunner>(new FakeDocsRunner());
        services.AddPatcherApp();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IEditorViewModelFactory>();
        var first = await EditorCorpus.OpenAsync(_temp, ct: TestContext.Current.CancellationToken);
        var second = await EditorCorpus.OpenAsync(_temp, folder: "second", ct: TestContext.Current.CancellationToken);

        using var one = factory.Create(first);
        using var two = factory.Create(second);

        Assert.Same(first, one.Session);
        Assert.Same(second, two.Session);
        Assert.NotSame(one, two);
        Assert.Same(factory, provider.GetRequiredService<IEditorViewModelFactory>());

        // The view-model got the container's window service: closing it asks that service to close the editor.
        await one.CloseCommand.ExecuteAsync(null);
        Assert.Same(first, Assert.Single(windows.Closed));
    }

    [Fact]
    public void The_clipboard_falls_back_to_one_that_cannot_copy_and_a_clipboard_of_the_host_wins()
    {
        var fallback = new ServiceCollection();
        fallback.AddPatcherApp();
        using var fallbackProvider = fallback.BuildServiceProvider();
        Assert.False(fallbackProvider.GetRequiredService<IClipboardService>().TrySetText("x"));

        var clipboard = new FakeClipboardService();
        var host = new ServiceCollection();
        host.AddSingleton<IClipboardService>(clipboard);
        host.AddPatcherApp();
        using var hostProvider = host.BuildServiceProvider();
        Assert.Same(clipboard, hostProvider.GetRequiredService<IClipboardService>());
    }

    [Fact]
    public void The_editor_factory_rejects_a_null_session()
    {
        using var provider = new ServiceCollection().AddPatcherApp().BuildServiceProvider();

        Assert.Throws<ArgumentNullException>(() => provider.GetRequiredService<IEditorViewModelFactory>().Create(null!));
    }

    [Fact]
    public void A_registration_made_before_is_kept_so_a_host_can_replace_a_service()
    {
        var runner = new FakePatchRunner();
        var services = new ServiceCollection();
        services.AddSingleton<IPatchRunner>(runner);

        services.AddPatcherApp();

        using var provider = services.BuildServiceProvider();
        Assert.Same(runner, provider.GetRequiredService<IPatchRunner>());
    }

    [Fact]
    public async Task The_game_assembly_service_is_disposed_with_the_container()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAppPaths>(new FakeAppPaths(_temp.Path));
        services.AddPatcherApp();
        var provider = services.BuildServiceProvider();
        var game = (GameAssemblyService)provider.GetRequiredService<IGameAssemblyService>();

        provider.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await game.FindMethodAsync(_temp.Path, CorpusGame.Simple("OnUpdate", CorpusGame.Update), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_editor_of_the_factory_tells_the_containers_code_service_about_a_reload()
    {
        var code = new FakeGameCodeService();
        var services = new ServiceCollection();
        services.AddSingleton<IAppPaths>(new FakeAppPaths(_temp.Path));
        services.AddSingleton<IDialogService>(new FakeDialogService());
        services.AddSingleton<IFilePickerService>(new FakeFilePickerService());
        services.AddSingleton<IWindowService>(new FakeWindowService());
        services.AddSingleton<IGameAssemblyService>(new FakeGameAssemblyService());
        services.AddSingleton<IGameCodeService>(code);
        services.AddSingleton<IPatchRunner>(new FakePatchRunner());
        services.AddSingleton<IUpdateCheckService>(new FakeUpdateCheckService());
        services.AddSingleton<IDocsRunner>(new FakeDocsRunner());
        services.AddPatcherApp();
        using var provider = services.BuildServiceProvider();
        var session = await EditorCorpus.OpenAsync(_temp, ct: TestContext.Current.CancellationToken);
        using var editor = provider.GetRequiredService<IEditorViewModelFactory>().Create(session);

        editor.OpenHookCommand.Execute(EditorCorpus.PlayerHurt.Id);
        await Assert.IsType<SimpleHookEditorViewModel>(editor.SelectedTab!.Content).OriginalIl!.ReloadCommand.ExecuteAsync(null);

        Assert.Single(code.Invalidations);
    }

    [Fact]
    public void The_game_code_service_is_disposed_with_the_container()
    {
        var services = new ServiceCollection();
        services.AddPatcherApp();
        var provider = services.BuildServiceProvider();
        var code = provider.GetRequiredService<IGameCodeService>();

        provider.Dispose();

        Assert.Throws<ObjectDisposedException>(() => code.BrowserFor(_temp.Path));
    }
}
