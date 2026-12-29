using Microsoft.Extensions.DependencyInjection;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Desktop.Services;
using Oxide.Patcher.Desktop.Tests.Support;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The startup of the application with and without a project path.
/// </summary>
public class StartupTests
{
    [Fact]
    public void The_first_argument_opens_the_project_in_an_editor_window_like_a_card_does()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var dialogs = new FakeDialogService();
            using var services = TestApp.Services(temp, dialogs);
            var path = await TestApp.WriteProjectAsync(temp.Combine("p"), "Opened from the command line");

            await services.GetRequiredService<StartupCoordinator>().RunAsync([path, "ignored"]);

            Assert.Empty(dialogs.Errors);
            var editor = WindowHelpers.FindWindow<EditorWindow>();
            Assert.NotNull(editor);
            Assert.Equal("Opened from the command line", ((EditorViewModel)editor.DataContext).Session.DisplayName);
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());

            // It went through the launcher's open path, so it is on the recent list.
            var recent = await services.GetRequiredService<IRecentProjectsStore>().LoadAsync(CancellationToken.None);
            Assert.Equal(Path.GetFullPath(path), Assert.Single(recent).Path);
        });
    }

    [Fact]
    public void Without_an_argument_only_the_launcher_shows()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);

            await services.GetRequiredService<StartupCoordinator>().RunAsync([]);

            Assert.NotNull(WindowHelpers.FindWindow<LauncherWindow>());
            Assert.Null(WindowHelpers.FindWindow<EditorWindow>());
            WindowHelpers.FindWindow<LauncherWindow>()!.Close();
        });
    }

    [Fact]
    public void A_project_that_cannot_be_opened_shows_the_launcher_and_an_error_that_names_the_file()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var dialogs = new FakeDialogService();
            using var services = TestApp.Services(temp, dialogs);
            var path = temp.Combine("gone", "missing.opproj");

            await services.GetRequiredService<StartupCoordinator>().RunAsync([path]);

            Assert.NotNull(WindowHelpers.FindWindow<LauncherWindow>());
            Assert.Null(WindowHelpers.FindWindow<EditorWindow>());
            var (title, message) = Assert.Single(dialogs.Errors);
            Assert.False(string.IsNullOrWhiteSpace(title));
            Assert.Contains("missing.opproj", message, StringComparison.Ordinal);
            WindowHelpers.FindWindow<LauncherWindow>()!.Close();
        });
    }
}
