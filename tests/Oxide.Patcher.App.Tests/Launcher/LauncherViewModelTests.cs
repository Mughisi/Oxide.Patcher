using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Launcher;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Projects;
using Xunit;

namespace Oxide.Patcher.App.Launcher;

public sealed class LauncherViewModelTests : IDisposable
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly MethodSignature _hurt = new(MethodExposure.Public, "System.Void", "Hurt", ["System.Single", "System.String"]);

    private readonly TempDirectory _temp = new();
    private readonly FakeRecentProjectsStore _store = new();
    private readonly FakeFilePickerService _picker = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeWindowService _windows = new();
    private readonly FakeClock _clock = new(_now);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private LauncherViewModel Create() => new(_store, _picker, _dialogs, _windows, _clock);

    private static SimpleHook Hook(string name) =>
        new(HookId.From("Assembly-CSharp.dll", "BasePlayer", _hurt, name), name, name, "A hook", "Player", "Assembly-CSharp.dll", "BasePlayer", _hurt, "hash=", false, null, null, 0, null)
        {
            InjectionIndex = 1,
            ReturnBehavior = ReturnBehavior.ExitWhenValidType,
            ArgumentBehavior = ArgumentBehavior.All
        };

    private async Task<string> WriteProjectAsync(string folder, string name = "Sample")
    {
        Directory.CreateDirectory(_temp.Combine(folder));
        var path = _temp.Combine(folder, "game.opproj");
        var layer = new Layer("main", LayerRole.Custom, false, "build-1", [new Manifest("Assembly-CSharp.dll", [Hook("AHook"), Hook("BHook")], [], [])]);
        await ProjectFile.SaveAsync(path, new Project(name, @"C:\Game\Managed", null, [layer]), Token);

        return path;
    }

    private static RecentProject Recent(string path, string name = "Sample", int minutesAgo = 5, int? hooks = 2) =>
        new(path, name, _now.AddMinutes(-minutesAgo), hooks);

    [Fact]
    public async Task Loads_recent_projects_newest_first()
    {
        _store.Projects.AddRange([Recent(@"C:\p\new.opproj", "New", 1, 867), Recent(@"C:\p\mid.opproj", "Mid", 60, 1), Recent(@"C:\p\old.opproj", "Old", 5000, null)]);
        var viewModel = Create();

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Equal(["New", "Mid", "Old"], viewModel.Projects.Select(static p => p.Name));
        Assert.Equal(["867 hooks", "1 hook", ""], viewModel.Projects.Select(static p => p.HookCountText));
        Assert.False(viewModel.IsBusy);
        Assert.Null(viewModel.Error);
    }

    [Fact]
    public async Task Loading_again_replaces_the_list_and_keeps_the_search()
    {
        _store.Projects.AddRange([Recent(@"C:\p\rust.opproj", "Rust"), Recent(@"C:\p\other.opproj", "Other")]);
        var viewModel = Create();
        await viewModel.LoadCommand.ExecuteAsync(null);
        var collection = viewModel.Projects;
        viewModel.SearchText = "rust";

        _store.Projects.Insert(0, Recent(@"C:\p\rust2.opproj", "Rust Two"));
        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Same(collection, viewModel.Projects);
        Assert.Equal(["Rust Two", "Rust"], viewModel.Projects.Select(static p => p.Name));
    }

    [Fact]
    public async Task Search_filters_by_name_and_path_ignoring_case()
    {
        _store.Projects.AddRange([Recent(@"C:\games\rust\Rust.opproj", "Rust Server"), Recent(@"C:\work\Valheim\v.opproj", "Mod"), Recent(@"C:\work\other.opproj", "Other")]);
        var viewModel = Create();
        await viewModel.LoadCommand.ExecuteAsync(null);

        viewModel.SearchText = "RUST";
        Assert.Equal(["Rust Server"], viewModel.Projects.Select(static p => p.Name));

        viewModel.SearchText = "valheim";
        Assert.Equal(["Mod"], viewModel.Projects.Select(static p => p.Name));

        viewModel.SearchText = "zzz";
        Assert.Empty(viewModel.Projects);

        viewModel.SearchText = "  ";
        Assert.Equal(["Rust Server", "Mod", "Other"], viewModel.Projects.Select(static p => p.Name));

        viewModel.SearchText = "";
        Assert.Equal(3, viewModel.Projects.Count);
    }

    [Fact]
    public async Task Open_file_uses_the_picker_opens_a_session_adds_to_recent_and_opens_the_editor()
    {
        var path = await WriteProjectAsync("a", "Rust Server");
        _picker.Answer(path);
        var viewModel = Create();
        var recentWhenEditorOpened = new List<RecentProject>();
        _windows.OnOpenEditor = _ => recentWhenEditorOpened.AddRange(_store.Projects);

        await viewModel.OpenFileCommand.ExecuteAsync(null);

        var call = Assert.Single(_picker.Calls);
        Assert.Equal("open", call.Kind);
        Assert.Contains(call.Filters!, static f => f.Pattern.Contains("*.opproj", StringComparison.Ordinal) && f.Pattern.Contains("*.opj", StringComparison.Ordinal));
        var session = Assert.Single(_windows.Opened);
        Assert.Equal(Path.GetFullPath(path), session.FilePath);
        var recent = Assert.Single(_store.Projects);
        Assert.Equal(new RecentProject(Path.GetFullPath(path), "Rust Server", _now, 2), recent);
        Assert.Equal([recent], recentWhenEditorOpened);
        Assert.Null(viewModel.Error);
        Assert.False(viewModel.IsBusy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_the_loader_could_not_read_is_listed_when_the_project_opens(bool damaged)
    {
        var path = await WriteProjectAsync("a");
        var layer = Path.Combine(Path.GetDirectoryName(path)!, "main.opj");
        if (damaged)
        {
            var text = await File.ReadAllTextAsync(layer, Token);
            const string type = "\"type\": \"Simple\"";
            var at = text.IndexOf(type, StringComparison.Ordinal);
            await File.WriteAllTextAsync(layer, string.Concat(text.AsSpan(0, at), "\"type\": \"Unknown\"", text.AsSpan(at + type.Length)), Token);
        }

        var viewModel = Create();

        Assert.True(await viewModel.OpenProjectAsync(path));

        _ = Assert.Single(_windows.Opened);
        if (!damaged)
        {
            Assert.Empty(_dialogs.DetailDialogs);

            return;
        }

        var dialog = Assert.Single(_dialogs.DetailDialogs);
        Assert.Equal(
            ("Project opened with problems", "Part of the project could not be loaded. Saving asks first before it writes the files without it."),
            (dialog.Title, dialog.Message));
        var reason = Assert.Single(dialog.Details);
        Assert.StartsWith("main.opj: ", reason, StringComparison.Ordinal);
        Assert.Contains("'AHook'", reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_layer_file_that_cannot_be_read_is_listed_when_the_project_opens_and_no_save_will_remove_it()
    {
        var path = await WriteProjectAsync("a");
        File.Delete(Path.Combine(Path.GetDirectoryName(path)!, "main.opj"));
        var viewModel = Create();

        Assert.True(await viewModel.OpenProjectAsync(path));

        var dialog = Assert.Single(_dialogs.DetailDialogs);
        Assert.Equal("Part of the project could not be loaded.", dialog.Message);
        Assert.Contains("main.opj", Assert.Single(dialog.Details), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Open_project_opens_a_path_like_a_card_does_and_says_so()
    {
        var path = await WriteProjectAsync("cli", "From the command line");
        var viewModel = Create();

        var opened = await viewModel.OpenProjectAsync(path);

        Assert.True(opened);
        Assert.Equal(Path.GetFullPath(path), Assert.Single(_windows.Opened).FilePath);
        Assert.Equal("From the command line", Assert.Single(_store.Projects).Name);
        Assert.Null(viewModel.Error);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task Open_project_reports_a_file_that_cannot_be_opened_without_throwing()
    {
        var viewModel = Create();

        var opened = await viewModel.OpenProjectAsync(_temp.Combine("missing", "gone.opproj"));

        Assert.False(opened);
        Assert.Contains("gone.opproj", viewModel.Error, StringComparison.Ordinal);
        Assert.Empty(_windows.Opened);
        Assert.Empty(_store.Projects);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task Open_file_does_nothing_when_the_picker_is_cancelled()
    {
        _picker.Answer(null);
        var viewModel = Create();

        await viewModel.OpenFileCommand.ExecuteAsync(null);

        Assert.Empty(_windows.Opened);
        Assert.Empty(_store.Projects);
        Assert.Null(viewModel.Error);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task Open_card_opens_the_session()
    {
        var path = await WriteProjectAsync("a", "Rust Server");
        _store.Projects.Add(Recent(Path.GetFullPath(path), "Rust Server", 10_000));
        var viewModel = Create();
        await viewModel.LoadCommand.ExecuteAsync(null);

        await viewModel.OpenCommand.ExecuteAsync(viewModel.Projects[0]);

        Assert.Equal(Path.GetFullPath(path), Assert.Single(_windows.Opened).FilePath);
        Assert.Empty(_picker.Calls);
        Assert.Empty(_dialogs.Confirmations);
        Assert.Equal(_now, Assert.Single(_store.Projects).LastOpened);
    }

    [Fact]
    public async Task A_project_that_fails_to_load_shows_an_error_and_is_not_added()
    {
        Directory.CreateDirectory(_temp.Combine("bad"));
        var path = _temp.Combine("bad", "broken.opproj");
        await File.WriteAllTextAsync(path, "this is not a project", Token);
        _picker.Answer(path);
        var viewModel = Create();

        await viewModel.OpenFileCommand.ExecuteAsync(null);

        Assert.False(string.IsNullOrWhiteSpace(viewModel.Error));
        Assert.DoesNotContain('\n', viewModel.Error!);
        Assert.Contains("broken.opproj", viewModel.Error, StringComparison.Ordinal);
        Assert.Empty(_store.Projects);
        Assert.Empty(_windows.Opened);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task The_error_is_cleared_when_the_next_command_starts()
    {
        _picker.Answer(_temp.Combine("nothing-here.opproj"));
        var viewModel = Create();
        await viewModel.OpenFileCommand.ExecuteAsync(null);
        Assert.NotNull(viewModel.Error);

        _picker.Answer(null);
        await viewModel.OpenFileCommand.ExecuteAsync(null);

        Assert.Null(viewModel.Error);
    }

    [Fact]
    public async Task A_missing_file_offers_to_remove_it_from_the_list()
    {
        var missing = _temp.Combine("gone", "game.opproj");
        _store.Projects.AddRange([Recent(missing, "Gone Game"), Recent(@"C:\keep\other.opproj", "Other")]);
        var viewModel = Create();
        await viewModel.LoadCommand.ExecuteAsync(null);
        _dialogs.ConfirmAnswer = true;

        await viewModel.OpenCommand.ExecuteAsync(viewModel.Projects[0]);

        var confirmation = Assert.Single(_dialogs.Confirmations);
        Assert.Equal("Gone Game no longer exists. Remove it from the list?", confirmation.Message);
        Assert.Equal(["Other"], _store.Projects.Select(static p => p.Name));
        Assert.Equal(["Other"], viewModel.Projects.Select(static p => p.Name));
        Assert.Empty(_windows.Opened);
        Assert.Null(viewModel.Error);
    }

    [Theory]
    [InlineData(@"\\?\")]
    [InlineData(@"\\.\")]
    public async Task A_device_path_card_is_not_probed_and_goes_to_the_normal_open_error_handling(string prefix)
    {
        // A network or device path counts as present without calling File.Exists, which can hang on a dead share.
        // The open then fails like any unreadable file: an error line, and no "no longer exists" question.
        var path = prefix + _temp.Combine("gone", "game.opproj");
        _store.Projects.Add(Recent(path, "Device Game"));
        var viewModel = Create();
        await viewModel.LoadCommand.ExecuteAsync(null);

        await viewModel.OpenCommand.ExecuteAsync(viewModel.Projects[0]);

        Assert.Empty(_dialogs.Confirmations);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.Error));
        Assert.Empty(_windows.Opened);
        Assert.Single(viewModel.Projects);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task A_missing_file_stays_in_the_list_when_the_user_says_no()
    {
        _store.Projects.Add(Recent(_temp.Combine("gone", "game.opproj"), "Gone Game"));
        var viewModel = Create();
        await viewModel.LoadCommand.ExecuteAsync(null);
        _dialogs.ConfirmAnswer = false;

        await viewModel.OpenCommand.ExecuteAsync(viewModel.Projects[0]);

        Assert.Single(_dialogs.Confirmations);
        Assert.Single(_store.Projects);
        Assert.Single(viewModel.Projects);
        Assert.Empty(_windows.Opened);
        Assert.Null(viewModel.Error);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task Remove_takes_the_card_off_the_list_without_asking()
    {
        _store.Projects.AddRange([Recent(@"C:\p\a.opproj", "A"), Recent(@"C:\p\b.opproj", "B")]);
        var viewModel = Create();
        await viewModel.LoadCommand.ExecuteAsync(null);

        await viewModel.RemoveCommand.ExecuteAsync(viewModel.Projects[0]);

        Assert.Equal(["B"], _store.Projects.Select(static p => p.Name));
        Assert.Equal(["B"], viewModel.Projects.Select(static p => p.Name));
        Assert.Empty(_dialogs.Confirmations);
    }

    [Fact]
    public async Task A_removed_card_stays_out_of_the_filtered_list_when_the_search_changes()
    {
        _store.Projects.AddRange([Recent(@"C:\p\a.opproj", "Alpha"), Recent(@"C:\p\b.opproj", "Beta")]);
        var viewModel = Create();
        await viewModel.LoadCommand.ExecuteAsync(null);
        await viewModel.RemoveCommand.ExecuteAsync(viewModel.Projects[0]);

        viewModel.SearchText = "a";
        viewModel.SearchText = "";

        Assert.Equal(["Beta"], viewModel.Projects.Select(static p => p.Name));
    }

    [Fact]
    public async Task Opening_is_not_reentrant()
    {
        var path = await WriteProjectAsync("a");
        var gate = new TaskCompletionSource();
        _picker.Gate = gate.Task;
        _picker.Answer(path);
        _store.Projects.Add(Recent(@"C:\p\a.opproj", "A"));
        var viewModel = Create();

        var first = viewModel.OpenFileCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsBusy);

        await viewModel.OpenFileCommand.ExecuteAsync(null);
        await viewModel.LoadCommand.ExecuteAsync(null);
        await viewModel.OpenCommand.ExecuteAsync(new ProjectCardViewModel(Recent(path), _clock));
        await viewModel.RemoveCommand.ExecuteAsync(new ProjectCardViewModel(Recent(@"C:\p\a.opproj", "A"), _clock));

        Assert.Single(_picker.Calls);
        Assert.Equal(0, _store.LoadCount);
        Assert.Empty(viewModel.Projects);
        Assert.Single(_store.Projects);
        Assert.Empty(_windows.Opened);
        Assert.False(viewModel.OpenFileCommand.CanExecute(null));
        Assert.False(viewModel.LoadCommand.CanExecute(null));

        gate.SetResult();
        await first;

        Assert.False(viewModel.IsBusy);
        Assert.Null(viewModel.Error);
        Assert.Single(_windows.Opened);
        Assert.True(viewModel.OpenFileCommand.CanExecute(null));
    }

    [Fact]
    public async Task Opening_a_project_still_succeeds_when_the_recent_list_cannot_be_written()
    {
        var path = await WriteProjectAsync("a");
        _store.AddException = new IOException("recent.json is in use");
        _picker.Answer(path);
        var viewModel = Create();

        await viewModel.OpenFileCommand.ExecuteAsync(null);

        Assert.Single(_windows.Opened);
        Assert.Equal("Could not update the recent projects list: recent.json is in use", viewModel.Error);
        Assert.False(viewModel.IsBusy);

        _store.AddException = new UnauthorizedAccessException("Access to the path is denied.");
        _picker.Answer(path);
        await viewModel.OpenFileCommand.ExecuteAsync(null);

        Assert.Equal(2, _windows.Opened.Count);
        Assert.Equal("Could not update the recent projects list: Access to the path is denied.", viewModel.Error);
    }

    [Fact]
    public async Task A_failed_remove_sets_the_error_and_keeps_the_card()
    {
        _store.Projects.Add(Recent(@"C:\p\a.opproj", "A"));
        var viewModel = Create();
        await viewModel.LoadCommand.ExecuteAsync(null);
        _store.RemoveException = new IOException("locked");

        await viewModel.RemoveCommand.ExecuteAsync(viewModel.Projects[0]);

        Assert.Equal("Could not update the recent projects list: locked", viewModel.Error);
        Assert.Single(viewModel.Projects);
        Assert.Single(_store.Projects);
        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task A_failed_remove_of_a_missing_file_also_sets_the_error()
    {
        _store.Projects.Add(Recent(_temp.Combine("gone", "game.opproj"), "Gone"));
        var viewModel = Create();
        await viewModel.LoadCommand.ExecuteAsync(null);
        _store.RemoveException = new UnauthorizedAccessException("denied");

        await viewModel.OpenCommand.ExecuteAsync(viewModel.Projects[0]);

        Assert.Equal("Could not update the recent projects list: denied", viewModel.Error);
        Assert.Single(viewModel.Projects);
    }

    [Fact]
    public async Task Cancellation_is_not_an_error_and_clears_busy()
    {
        var viewModel = Create();
        _store.LoadException = new OperationCanceledException();

        await viewModel.LoadCommand.ExecuteAsync(null);

        Assert.Null(viewModel.Error);
        Assert.False(viewModel.IsBusy);

        var path = await WriteProjectAsync("a");
        _store.LoadException = null;
        _store.AddException = new OperationCanceledException();
        _picker.Answer(path);
        await viewModel.OpenFileCommand.ExecuteAsync(null);

        Assert.Null(viewModel.Error);
        Assert.False(viewModel.IsBusy);
        Assert.Empty(_windows.Opened);
    }

    [Fact]
    public async Task An_unexpected_exception_is_not_swallowed_and_busy_is_cleared()
    {
        var viewModel = Create();
        _picker.Answer(" ");

        await Assert.ThrowsAsync<ArgumentException>(() => viewModel.OpenFileCommand.ExecuteAsync(null));

        Assert.False(viewModel.IsBusy);

        _store.LoadException = new InvalidOperationException("boom");
        await Assert.ThrowsAsync<InvalidOperationException>(() => viewModel.LoadCommand.ExecuteAsync(null));
        Assert.False(viewModel.IsBusy);
    }

    [Theory]
    [InlineData(0, "opened just now")]
    [InlineData(59, "opened just now")]
    [InlineData(60, "opened 1 minute ago")]
    [InlineData(3 * 60 + 30, "opened 3 minutes ago")]
    [InlineData(59 * 60, "opened 59 minutes ago")]
    [InlineData(60 * 60, "opened 1 hour ago")]
    [InlineData(5 * 3600, "opened 5 hours ago")]
    [InlineData(23 * 3600 + 3599, "opened 23 hours ago")]
    [InlineData(24 * 3600, "opened 1 day ago")]
    [InlineData(3 * 86400 + 100, "opened 3 days ago")]
    [InlineData(30 * 86400, "opened 30 days ago")]
    [InlineData(-120, "opened just now")]
    public void Last_opened_text_uses_the_injected_clock(int secondsAgo, string expected)
    {
        var card = new ProjectCardViewModel(new RecentProject(@"C:\p\a.opproj", "A", _now.AddSeconds(-secondsAgo), null), _clock);

        Assert.Equal(expected, card.LastOpenedText);
    }

    [Fact]
    public void Last_opened_text_follows_the_clock_and_falls_back_to_a_date_after_30_days()
    {
        var card = new ProjectCardViewModel(new RecentProject(@"C:\p\a.opproj", "A", _now, null), _clock);
        Assert.Equal("opened just now", card.LastOpenedText);

        _clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal("opened 2 hours ago", card.LastOpenedText);

        _clock.Advance(TimeSpan.FromDays(31));
        Assert.Equal("opened on 2026-12-21", card.LastOpenedText);
    }

    [Fact]
    public void A_card_exposes_the_recent_project_facts()
    {
        var card = new ProjectCardViewModel(Recent(@"C:\p\a.opproj", "A", 5, 867), _clock);

        Assert.Equal("A", card.Name);
        Assert.Equal(@"C:\p\a.opproj", card.Path);
        Assert.Equal("867 hooks", card.HookCountText);
        Assert.Equal("1 hook", new ProjectCardViewModel(Recent(@"C:\p\a.opproj", hooks: 1), _clock).HookCountText);
        Assert.Equal("0 hooks", new ProjectCardViewModel(Recent(@"C:\p\a.opproj", hooks: 0), _clock).HookCountText);
        Assert.Equal(string.Empty, new ProjectCardViewModel(Recent(@"C:\p\a.opproj", hooks: null), _clock).HookCountText);
    }

    [Fact]
    public void FolderExists_checks_the_projects_folder_once_on_first_read()
    {
        Directory.CreateDirectory(_temp.Combine("here"));
        var existing = new ProjectCardViewModel(Recent(_temp.Combine("here", "a.opproj")), _clock);
        var missing = new ProjectCardViewModel(Recent(_temp.Combine("nowhere", "a.opproj")), _clock);

        Directory.Delete(_temp.Combine("here"));
        Assert.False(existing.FolderExists);

        Directory.CreateDirectory(_temp.Combine("here"));
        Assert.False(existing.FolderExists);

        Directory.CreateDirectory(_temp.Combine("nowhere"));
        Assert.True(missing.FolderExists);
        Directory.Delete(_temp.Combine("nowhere"));
        Assert.True(missing.FolderExists);
    }

    [Theory]
    [InlineData(@"\\server\share\game\a.opproj")]
    [InlineData("//server/share/game/a.opproj")]
    [InlineData(@"\\?\C:\game\a.opproj")]
    [InlineData(@"\\.\pipe\a.opproj")]
    public void FolderExists_does_not_probe_network_or_device_paths(string path)
    {
        var card = new ProjectCardViewModel(Recent(path), _clock);

        Assert.True(card.FolderExists);
    }

    [Fact]
    public void FolderExists_is_false_for_a_path_that_cannot_exist()
    {
        Assert.False(new ProjectCardViewModel(Recent("a.opproj"), _clock).FolderExists);
        Assert.False(new ProjectCardViewModel(Recent(string.Empty), _clock).FolderExists);
    }

    [Fact]
    public void A_card_makes_no_claim_about_the_hooks()
    {
        var members = typeof(ProjectCardViewModel).GetProperties().Select(static p => p.Name);
        Assert.DoesNotContain(members, static name => name.Contains("Status", StringComparison.OrdinalIgnoreCase) || name.Contains("UpToDate", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Constructors_reject_null_arguments()
    {
        Assert.Throws<ArgumentNullException>(() => new LauncherViewModel(null!, _picker, _dialogs, _windows, _clock));
        Assert.Throws<ArgumentNullException>(() => new LauncherViewModel(_store, null!, _dialogs, _windows, _clock));
        Assert.Throws<ArgumentNullException>(() => new LauncherViewModel(_store, _picker, null!, _windows, _clock));
        Assert.Throws<ArgumentNullException>(() => new LauncherViewModel(_store, _picker, _dialogs, null!, _clock));
        Assert.Throws<ArgumentNullException>(() => new LauncherViewModel(_store, _picker, _dialogs, _windows, null!));
        Assert.Throws<ArgumentNullException>(() => new ProjectCardViewModel(null!, _clock));
        Assert.Throws<ArgumentNullException>(() => new ProjectCardViewModel(Recent(@"C:\p\a.opproj"), null!));
    }
}
