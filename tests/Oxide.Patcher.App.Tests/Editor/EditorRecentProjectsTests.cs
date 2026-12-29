using Microsoft.Extensions.DependencyInjection;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Launcher;
using Oxide.Patcher.App.ViewModels.Shell;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// A project that Save As wrote to a new file is on the launcher's recent list, like one that was opened. The editor is the one the container makes, as in the application.
/// </summary>
public sealed class EditorRecentProjectsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeFilePickerService _picker = new();
    private readonly FakeRecentProjectsStore _recent = new();
    private readonly ServiceProvider _services;

    public EditorRecentProjectsTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDialogService>(_dialogs);
        services.AddSingleton<IFilePickerService>(_picker);
        services.AddSingleton<IWindowService>(new FakeWindowService());
        services.AddSingleton<IRecentProjectsStore>(_recent);
        services.AddSingleton<IGameAssemblyService>(new FakeGameAssemblyService());
        services.AddSingleton<IPatchRunner>(new FakePatchRunner());
        services.AddSingleton<IUpdateCheckService>(new FakeUpdateCheckService());
        services.AddSingleton<IDocsRunner>(new FakeDocsRunner());
        services.AddPatcherApp();
        _services = services.BuildServiceProvider();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    private EditorViewModel Edit(ProjectSession session) => _services.GetRequiredService<IEditorViewModelFactory>().Create(session);

    [Fact]
    public async Task SaveAs_puts_the_new_file_on_top_of_the_recent_list_as_opening_it_does_and_keeps_the_old_entry()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ct: Token);
        var old = new RecentProject(session.FilePath!, "Old", DateTimeOffset.UnixEpoch, 1);
        _recent.Projects.Add(old);
        using var editor = Edit(session);
        var target = _temp.Combine("elsewhere", "copy.opproj");
        _picker.Answer(target);
        var before = DateTimeOffset.UtcNow;

        await editor.SaveAsCommand.ExecuteAsync(null);

        Assert.Null(editor.Error);
        Assert.Null(editor.Notice);
        Assert.Equal(2, _recent.Projects.Count);
        var saved = _recent.Projects[0];
        Assert.Equal(target, saved.Path);
        Assert.InRange(saved.LastOpened, before, DateTimeOffset.UtcNow);
        Assert.Equal(old, _recent.Projects[1]);

        // Opening the file from the launcher gives the same entry, apart from the time.
        Assert.True(await _services.GetRequiredService<LauncherViewModel>().OpenProjectAsync(target));
        Assert.Equal(2, _recent.Projects.Count);
        Assert.Equal(_recent.Projects[0] with { LastOpened = saved.LastOpened }, saved);
    }

    [Fact]
    public async Task Save_of_a_bare_opj_which_asks_for_a_project_file_adds_that_file()
    {
        var (session, _) = await EditorCorpus.OpenBareOpjAsync(_temp, ct: Token);
        using var editor = Edit(session);
        var target = _temp.Combine("target", "game.opproj");
        _picker.Answer(target);

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.Error);
        Assert.Equal(target, Assert.Single(_recent.Projects).Path);
    }

    [Fact]
    public async Task A_cancelled_a_declined_and_a_failed_SaveAs_and_a_plain_Save_add_nothing()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ct: Token);
        using var editor = Edit(session);

        _picker.Answer(null);
        await editor.SaveAsCommand.ExecuteAsync(null);
        Assert.Empty(_recent.Projects);

        _dialogs.ConfirmAnswer = false;
        _picker.Answer(_temp.Combine("elsewhere", "copy.opproj"));
        await editor.SaveAsCommand.ExecuteAsync(null);
        Assert.Empty(_recent.Projects);

        // The folder of the target is a file: the write fails.
        _dialogs.ConfirmAnswer = true;
        await File.WriteAllTextAsync(_temp.Combine("blocked"), "a file", Token);
        _picker.Answer(_temp.Combine("blocked", "copy.opproj"));
        await editor.SaveAsCommand.ExecuteAsync(null);
        Assert.StartsWith("Could not save: ", editor.Error, StringComparison.Ordinal);
        Assert.Empty(_recent.Projects);

        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(editor.Error);
        Assert.Empty(_recent.Projects);
    }

    [Fact]
    public async Task A_recent_list_that_cannot_be_written_leaves_the_save_a_success_with_a_notice()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ct: Token);
        using var editor = Edit(session);
        var target = _temp.Combine("elsewhere", "copy.opproj");
        _picker.Answer(target);
        _recent.AddException = new IOException("recent.json is locked");

        await editor.SaveAsCommand.ExecuteAsync(null);

        Assert.Null(editor.Error);
        Assert.Equal("The project is saved, but the recent projects list could not be updated: recent.json is locked", editor.Notice);
        Assert.Equal(target, session.FilePath);
        Assert.False(session.IsDirty);
        Assert.True(File.Exists(target));
    }
}
