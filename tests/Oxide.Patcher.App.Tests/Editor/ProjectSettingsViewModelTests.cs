using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Patching;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

public sealed class ProjectSettingsViewModelTests : IDisposable
{
    private const string _coreName = "Oxide.Core.dll";

    private readonly TempDirectory _temp = new();
    private readonly FakeFilePickerService _picker = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    /// <summary>
    /// A project that points at nothing yet.
    /// </summary>
    private static Project Blank() => EditorCorpus.Project() with { TargetDirectory = string.Empty, OxideCorePath = null };

    private async Task<(ProjectSession Session, ProjectSettingsViewModel Settings)> CreateAsync(Project? project = null)
    {
        var session = await EditorCorpus.OpenAsync(_temp, project ?? Blank(), ct: Token);

        return (session, new ProjectSettingsViewModel(session, (description, edit) => Apply(session, description, edit), _picker));
    }

    /// <summary>
    /// What the shell's <c>ApplyEdit</c> does: false for an edit that changes nothing.
    /// </summary>
    private static bool Apply(ProjectSession session, string description, Func<Project, Project> edit)
    {
        try
        {
            session.Apply(description, edit);

            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private string Folder(string name, bool withOxideCore = false)
    {
        var folder = _temp.Combine(name);
        Directory.CreateDirectory(folder);
        if (withOxideCore)
        {
            File.WriteAllBytes(Path.Combine(folder, _coreName), [0]);
        }

        return folder;
    }

    // ------------------------------------------------------------------------------------------------------------------------ loading

    [Fact]
    public async Task Starts_with_the_values_of_the_project()
    {
        var core = Path.Combine("lib", _coreName);
        var (_, settings) = await CreateAsync(EditorCorpus.Project("My project") with { TargetDirectory = @"C:\Game\Managed", OxideCorePath = core });

        Assert.Equal("My project", settings.Name);
        Assert.Equal(@"C:\Game\Managed", settings.GameFolder);
        Assert.Equal(core, settings.OxideCorePath); // The path the project stores: relative to the game folder.
        Assert.False(settings.HasErrors);
        Assert.Null(settings.GameFolderError);
        Assert.Null(settings.OxideCorePathError);
    }

    [Fact]
    public async Task A_project_without_an_Oxide_Core_path_shows_an_empty_text_and_the_default_name_as_placeholder()
    {
        var (_, settings) = await CreateAsync();

        Assert.Equal(string.Empty, settings.GameFolder);
        Assert.Equal(string.Empty, settings.OxideCorePath);
        Assert.Equal("Oxide.Core.dll", settings.OxideCorePlaceholder);
    }

    // ------------------------------------------------------------------------------------------------------------------------ commit

    [Fact]
    public async Task Setting_the_game_folder_is_one_undoable_edit()
    {
        var (session, settings) = await CreateAsync();
        var folder = Folder("game");
        var before = session.Project;

        settings.GameFolder = folder;
        Assert.Equal(before, session.Project); // Typing changes nothing until it is committed.
        Assert.True(settings.Commit());

        Assert.Equal(folder, session.Project.TargetDirectory);
        Assert.True(session.IsDirty);
        Assert.True(session.CanUndo);
        Assert.True(session.Undo());
        Assert.Equal(before, session.Project);
        Assert.False(session.CanUndo);
        Assert.False(session.IsDirty);

        // The view-model follows the undo.
        Assert.Equal(string.Empty, settings.GameFolder);
    }

    [Fact]
    public async Task Changing_the_setting_is_one_undoable_edit()
    {
        var (session, settings) = await CreateAsync();
        var before = session.Project;
        Assert.True(settings.VerifyWhenPatching);
        settings.Name = "Typed, not committed";
        var raised = new List<string?>();
        settings.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        settings.VerifyWhenPatching = false;

        // Applied at once, on its own: the text that is pending stays pending.
        Assert.Equal(before with { VerifyWhenPatching = false }, session.Project);
        Assert.False(settings.VerifyWhenPatching);
        Assert.Equal("Typed, not committed", settings.Name);
        Assert.True(settings.HasPendingEdits);
        Assert.Contains(nameof(ProjectSettingsViewModel.VerifyWhenPatching), raised);

        raised.Clear();
        Assert.True(session.Undo());
        Assert.Equal(before, session.Project);
        Assert.False(session.CanUndo);
        Assert.True(settings.VerifyWhenPatching);
        Assert.Contains(nameof(ProjectSettingsViewModel.VerifyWhenPatching), raised);
        Assert.Equal("Typed, not committed", settings.Name);

        Assert.True(session.Redo());
        Assert.False(settings.VerifyWhenPatching);
    }

    [Fact]
    public async Task A_refused_change_of_the_setting_leaves_it_as_the_project_has_it()
    {
        var session = await EditorCorpus.OpenAsync(_temp, Blank(), ct: Token);
        using var settings = new ProjectSettingsViewModel(session, static (_, _) => false, _picker);
        var raised = new List<string?>();
        settings.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        settings.VerifyWhenPatching = false;

        // The check box asks again and gets the old value.
        Assert.True(settings.VerifyWhenPatching);
        Assert.Contains(nameof(ProjectSettingsViewModel.VerifyWhenPatching), raised);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task All_pending_fields_are_committed_as_one_edit()
    {
        var (session, settings) = await CreateAsync();
        var folder = Folder("game");
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllBytes(Path.Combine(folder, "lib", _coreName), [0]);
        var before = session.Project;

        settings.Name = "Renamed";
        settings.GameFolder = folder;
        settings.OxideCorePath = Path.Combine(folder, "lib", _coreName);
        Assert.True(settings.Commit());

        Assert.Equal("Renamed", session.Project.Name);
        Assert.Equal(folder, session.Project.TargetDirectory);
        Assert.Equal(Path.Combine("lib", _coreName), session.Project.OxideCorePath);
        Assert.True(session.Undo());
        Assert.Equal(before, session.Project);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task Committing_with_nothing_pending_applies_nothing()
    {
        var (session, settings) = await CreateAsync();

        Assert.False(settings.Commit());

        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task Typing_the_same_value_again_applies_nothing()
    {
        var (session, settings) = await CreateAsync(EditorCorpus.Project() with { TargetDirectory = @"C:\Game\Managed" });
        settings.GameFolder = @"C:\Game\Managed  ";

        Assert.False(settings.Commit());
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task Texts_are_trimmed_and_an_empty_Oxide_Core_text_stores_none()
    {
        var (session, settings) = await CreateAsync(Blank() with { OxideCorePath = Path.Combine("lib", _coreName) });
        var folder = Folder("game");

        settings.GameFolder = "  " + folder + "  ";
        settings.OxideCorePath = "   ";
        settings.Name = "  Padded  ";
        Assert.True(settings.Commit());

        Assert.Equal(folder, session.Project.TargetDirectory);
        Assert.Null(session.Project.OxideCorePath);
        Assert.Equal("Padded", session.Project.Name);
    }

    [Fact]
    public async Task The_game_folder_may_be_cleared()
    {
        var folder = Folder("game");
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = folder });

        settings.GameFolder = string.Empty;

        Assert.False(settings.HasErrors);
        Assert.True(settings.Commit());
        Assert.Equal(string.Empty, session.Project.TargetDirectory);
    }

    [Fact]
    public async Task A_refused_edit_applies_nothing_and_keeps_the_text()
    {
        var session = await EditorCorpus.OpenAsync(_temp, Blank(), ct: Token);
        var settings = new ProjectSettingsViewModel(session, (_, _) => false, _picker);
        settings.Name = "Renamed";

        Assert.False(settings.Commit());

        Assert.Equal("Renamed", settings.Name);
        Assert.False(session.CanUndo);
    }

    // ------------------------------------------------------------------------------------------------------------------------ validation

    [Fact]
    public async Task Invalid_folder_shows_an_error()
    {
        var (session, settings) = await CreateAsync();
        var missing = _temp.Combine("nowhere");

        settings.GameFolder = missing;
        Assert.Null(settings.GameFolderError); // Typing does not probe the disk.
        settings.Refresh();

        Assert.Equal("Folder does not exist.", settings.GameFolderError);
        Assert.True(settings.HasErrors);
        Assert.False(settings.Commit());
        Assert.False(session.CanUndo);
        Assert.Equal(string.Empty, session.Project.TargetDirectory);
        Assert.Equal(missing, settings.GameFolder); // The text stays.

        Directory.CreateDirectory(missing);
        settings.GameFolder = missing + " "; // Typing again clears the old answer; the next commit asks again.
        Assert.Null(settings.GameFolderError);
        Assert.False(settings.HasErrors);
        Assert.True(settings.Commit());
    }

    [Fact]
    public async Task An_invalid_field_blocks_the_valid_ones()
    {
        var (session, settings) = await CreateAsync();

        settings.Name = "Renamed";
        settings.GameFolder = _temp.Combine("nowhere");

        Assert.False(settings.Commit()); // The commit asks the disk and finds the folder missing.
        Assert.Equal("Folder does not exist.", settings.GameFolderError);
        Assert.Equal("Corpus", session.Project.Name);
        Assert.Equal("Renamed", settings.Name);
    }

    [Fact]
    public async Task The_error_is_raised_as_a_property_change()
    {
        var (_, settings) = await CreateAsync();
        var changed = new List<string?>();
        settings.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        settings.GameFolder = _temp.Combine("nowhere");
        settings.Refresh();

        Assert.Contains(nameof(ProjectSettingsViewModel.GameFolderError), changed);
        Assert.Contains(nameof(ProjectSettingsViewModel.HasErrors), changed);
    }

    [Fact]
    public async Task An_Oxide_Core_file_that_is_not_there_shows_an_error()
    {
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = Folder("game") });

        settings.OxideCorePath = Path.Combine("lib", _coreName);
        settings.Refresh();

        Assert.Equal("Oxide.Core.dll was not found there.", settings.OxideCorePathError);
        Assert.True(settings.HasErrors);
        Assert.False(settings.Commit());
        Assert.Null(session.Project.OxideCorePath);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task An_Oxide_Core_file_under_the_game_folder_is_valid_and_a_folder_is_not()
    {
        var folder = Folder("game", withOxideCore: true);
        var (_, settings) = await CreateAsync(Blank() with { TargetDirectory = folder });

        settings.OxideCorePath = Path.Combine(folder, _coreName);
        settings.Refresh();
        Assert.Null(settings.OxideCorePathError);

        // A folder is not the file; the stored path is the file's.
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllBytes(Path.Combine(folder, "lib", _coreName), [0]);
        settings.OxideCorePath = "lib";
        settings.Refresh();
        Assert.Equal("Oxide.Core.dll was not found there.", settings.OxideCorePathError);
    }

    [Fact]
    public async Task A_relative_Oxide_Core_path_is_checked_against_the_game_folder_and_kept_as_typed()
    {
        var (session, settings) = await CreateAsync();
        var folder = Folder("game");
        Directory.CreateDirectory(Path.Combine(folder, "Managed"));
        File.WriteAllBytes(Path.Combine(folder, "Managed", _coreName), [0]);

        settings.GameFolder = folder;
        settings.OxideCorePath = "  Managed/Oxide.Core.dll  ";
        settings.Refresh();
        Assert.Null(settings.OxideCorePathError);

        settings.OxideCorePath = Path.Combine("bin", _coreName);
        settings.Refresh();
        Assert.Equal("Oxide.Core.dll was not found there.", settings.OxideCorePathError);

        settings.OxideCorePath = "  Managed/Oxide.Core.dll  ";
        Assert.True(settings.Commit());
        Assert.Equal("Managed/Oxide.Core.dll", session.Project.OxideCorePath); // As typed (trimmed): the engine reads it relative to the game folder.
        Assert.Equal("Managed/Oxide.Core.dll", settings.OxideCorePath);
    }

    [Fact]
    public async Task Typing_the_default_name_stores_none()
    {
        var folder = Folder("game", withOxideCore: true);
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = folder, OxideCorePath = Path.Combine("lib", _coreName) });

        settings.OxideCorePath = "Oxide.Core.dll";

        Assert.Null(settings.OxideCorePathError);
        Assert.True(settings.Commit());
        Assert.Null(session.Project.OxideCorePath);
        Assert.Equal(string.Empty, settings.OxideCorePath);
    }

    [Fact]
    public async Task An_absolute_path_inside_the_game_folder_is_stored_relative()
    {
        var folder = Folder("game");
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllBytes(Path.Combine(folder, "lib", _coreName), [0]);
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = folder });
        var before = session.Project;

        settings.OxideCorePath = Path.Combine(folder, "lib", _coreName);
        Assert.Null(settings.OxideCorePathError);
        Assert.True(settings.Commit());

        var relative = Path.GetRelativePath(folder, Path.Combine(folder, "lib", _coreName));
        Assert.Equal(relative, session.Project.OxideCorePath);
        Assert.Equal(relative, settings.OxideCorePath); // The text shows what is stored.
        Assert.True(session.Undo());
        Assert.Equal(before, session.Project);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task An_absolute_path_to_the_default_file_in_the_game_folder_stores_none()
    {
        var folder = Folder("game", withOxideCore: true);
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = folder, OxideCorePath = Path.Combine("lib", _coreName) });

        settings.OxideCorePath = Path.Combine(folder, _coreName);
        Assert.Null(settings.OxideCorePathError);
        Assert.True(settings.Commit());

        Assert.Null(session.Project.OxideCorePath);
        Assert.True(session.Undo()); // One undoable edit.
        Assert.Equal(Path.Combine("lib", _coreName), session.Project.OxideCorePath);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task An_absolute_path_outside_the_game_folder_is_rejected()
    {
        var folder = Folder("game", withOxideCore: true);
        var elsewhere = Path.Combine(Folder("oxide", withOxideCore: true), _coreName);
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = folder });

        settings.OxideCorePath = elsewhere;

        Assert.Equal("Oxide.Core.dll must be inside the game folder (copy it there).", settings.OxideCorePathError);
        Assert.True(settings.HasErrors);
        Assert.False(settings.Commit());
        Assert.False(session.CanUndo);
        Assert.Null(session.Project.OxideCorePath);
        Assert.Equal(elsewhere, settings.OxideCorePath); // The text stays.
    }

    [Fact]
    public async Task A_folder_that_only_starts_with_the_name_of_the_game_folder_is_not_inside_it()
    {
        var folder = Folder("game", withOxideCore: true);
        var sibling = Path.Combine(Folder("game2", withOxideCore: true), _coreName);
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = folder });

        settings.OxideCorePath = sibling;

        Assert.Equal("Oxide.Core.dll must be inside the game folder (copy it there).", settings.OxideCorePathError);
        Assert.False(settings.Commit());
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task An_absolute_path_is_inside_the_game_folder_without_regard_to_case_on_Windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths are not case sensitive.");
        var folder = Folder("game");
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllBytes(Path.Combine(folder, "lib", _coreName), [0]);
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = folder });

        settings.OxideCorePath = Path.Combine(folder, "lib", _coreName).ToUpperInvariant();

        Assert.Null(settings.OxideCorePathError);
        Assert.True(settings.Commit());
        Assert.Equal(Path.Combine("LIB", _coreName.ToUpperInvariant()), session.Project.OxideCorePath);
    }

    [Fact]
    public async Task An_absolute_path_without_a_game_folder_is_rejected()
    {
        var elsewhere = Path.Combine(Folder("oxide", withOxideCore: true), _coreName);
        var (_, settings) = await CreateAsync();

        settings.OxideCorePath = elsewhere;

        Assert.Equal("Oxide.Core.dll must be inside the game folder (copy it there).", settings.OxideCorePathError);
    }

    [Fact]
    public async Task Network_and_device_game_folders_are_not_probed_and_give_no_error()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Network paths are Windows paths.");
        var (session, settings) = await CreateAsync();

        settings.GameFolder = @"\\nowhere.invalid\share\Managed";
        settings.OxideCorePath = Path.Combine("lib", _coreName);

        Assert.Null(settings.GameFolderError);
        Assert.Null(settings.OxideCorePathError);
        Assert.True(settings.Commit());
        Assert.Equal(@"\\nowhere.invalid\share\Managed", session.Project.TargetDirectory);
        Assert.Equal(Path.Combine("lib", _coreName), session.Project.OxideCorePath);

        settings.GameFolder = @"\\?\C:\Nowhere";
        Assert.Null(settings.GameFolderError);
    }

    [Fact]
    public async Task An_absolute_path_under_a_network_game_folder_is_stored_relative()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Network paths are Windows paths.");
        var (session, settings) = await CreateAsync();

        settings.GameFolder = @"\\nowhere.invalid\share\Managed";
        settings.OxideCorePath = @"\\nowhere.invalid\share\Managed\lib\Oxide.Core.dll";

        Assert.Null(settings.OxideCorePathError);
        Assert.True(settings.Commit());
        Assert.Equal(Path.Combine("lib", _coreName), session.Project.OxideCorePath);
    }

    [Fact]
    public async Task A_project_name_must_not_be_empty()
    {
        var (session, settings) = await CreateAsync();

        settings.Name = "   ";

        Assert.NotNull(settings.NameError);
        Assert.True(settings.HasErrors);
        Assert.False(settings.Commit());
        Assert.Equal("Corpus", session.Project.Name);

        settings.Name = "Fixed";
        Assert.Null(settings.NameError);
        Assert.True(settings.Commit());
    }

    [Fact]
    public async Task An_existing_bad_value_is_only_an_error_when_the_user_changes_it()
    {
        // Rust.opj points at D:\Servers\...: opening the settings must not block a rename.
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = _temp.Combine("gone") });

        Assert.Null(settings.GameFolderError);
        settings.Name = "Renamed";
        Assert.True(settings.Commit());
        Assert.Equal("Renamed", session.Project.Name);
    }

    // ------------------------------------------------------------------------------------------------------------------------ what is not edited is kept

    [Fact]
    public async Task A_rename_keeps_a_loaded_absolute_Oxide_Core_path_outside_the_game_folder()
    {
        var absolute = Path.Combine(Folder("oxide", withOxideCore: true), _coreName);
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = Folder("game"), OxideCorePath = absolute });

        settings.Name = "Renamed";
        Assert.False(settings.HasErrors);
        Assert.True(settings.Commit());

        Assert.Equal(absolute, session.Project.OxideCorePath);
        Assert.Equal("Renamed", session.Project.Name);
    }

    [Fact]
    public async Task A_rename_keeps_a_loaded_explicit_default_name()
    {
        var folder = Folder("game", withOxideCore: true);
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = folder, OxideCorePath = "Oxide.Core.dll" });

        settings.Name = "Renamed";
        Assert.True(settings.Commit());

        Assert.Equal("Oxide.Core.dll", session.Project.OxideCorePath);
    }

    [Fact]
    public async Task A_rename_keeps_a_loaded_absolute_path_inside_the_game_folder()
    {
        var folder = Folder("game", withOxideCore: true);
        var inside = Path.Combine(folder, _coreName);
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = folder, OxideCorePath = inside });

        settings.Name = "Renamed";
        Assert.True(settings.Commit());

        Assert.Equal(inside, session.Project.OxideCorePath);
    }

    [Fact]
    public async Task A_rename_keeps_the_game_folder_byte_for_byte()
    {
        var odd = Folder("Game") + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "gAmE" + Path.DirectorySeparatorChar;
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = odd });
        var loaded = session.Project.TargetDirectory;
        Assert.EndsWith("gAmE" + Path.DirectorySeparatorChar, loaded, StringComparison.Ordinal);

        settings.Name = "Renamed";
        Assert.True(settings.Commit());

        Assert.Equal(loaded, session.Project.TargetDirectory);
    }

    [Fact]
    public async Task A_rename_keeps_a_game_folder_that_has_spaces_around_it()
    {
        // The loader would resolve such a value, so it is put in the project by an edit before the settings are made.
        var session = await EditorCorpus.OpenAsync(_temp, Blank(), ct: Token);
        session.Apply("odd", project => project with { TargetDirectory = "  C:\\Gone\\Managed  " });
        var settings = new ProjectSettingsViewModel(session, (description, edit) => Apply(session, description, edit), _picker);

        settings.Name = "Renamed";
        Assert.True(settings.Commit());

        Assert.Equal("  C:\\Gone\\Managed  ", session.Project.TargetDirectory);
    }

    [Fact]
    public async Task A_game_folder_commit_keeps_the_Oxide_Core_path()
    {
        var absolute = Path.Combine(Folder("oxide", withOxideCore: true), _coreName);
        var (session, settings) = await CreateAsync(Blank() with { OxideCorePath = absolute });

        settings.GameFolder = Folder("game");
        Assert.True(settings.Commit());

        Assert.Equal(absolute, session.Project.OxideCorePath);
    }

    [Fact]
    public async Task A_name_the_user_did_not_edit_is_kept_as_it_is()
    {
        var (session, settings) = await CreateAsync(Blank() with { Name = " Spaced " });

        settings.GameFolder = Folder("game");
        Assert.True(settings.Commit());

        Assert.Equal(" Spaced ", session.Project.Name);
    }

    // ------------------------------------------------------------------------------------------------------------------------ file-system access

    [Fact]
    public async Task Typing_performs_no_file_system_call()
    {
        var probe = new CountingFileSystemProbe();
        var session = await EditorCorpus.OpenAsync(_temp, Blank(), ct: Token);
        var settings = new ProjectSettingsViewModel(session, (description, edit) => Apply(session, description, edit), _picker, probe);

        settings.Name = "Renamed";
        settings.GameFolder = _temp.Combine("nowhere");
        settings.OxideCorePath = Path.Combine("lib", _coreName);
        settings.OxideCorePath = Path.Combine(Folder("oxide"), _coreName); // The inside/outside rule is pure.
        settings.GameFolder = Folder("game");

        Assert.Equal(0, probe.Calls);
        Assert.Equal("Oxide.Core.dll must be inside the game folder (copy it there).", settings.OxideCorePathError);
    }

    [Fact]
    public async Task Commit_and_Refresh_ask_the_disk()
    {
        var probe = new CountingFileSystemProbe();
        var session = await EditorCorpus.OpenAsync(_temp, Blank(), ct: Token);
        var settings = new ProjectSettingsViewModel(session, (description, edit) => Apply(session, description, edit), _picker, probe);
        settings.GameFolder = Folder("game");

        settings.Refresh();
        var afterRefresh = probe.Calls;
        Assert.True(afterRefresh >= 1);

        Assert.True(settings.Commit());
        Assert.True(probe.Calls > afterRefresh);
    }

    [Fact]
    public async Task A_hook_edit_does_not_ask_the_disk_again()
    {
        var probe = new CountingFileSystemProbe();
        var session = await EditorCorpus.OpenAsync(_temp, Blank(), ct: Token);
        var settings = new ProjectSettingsViewModel(session, (description, edit) => Apply(session, description, edit), _picker, probe);
        settings.GameFolder = Folder("game");
        settings.Refresh();
        var before = probe.Calls;

        session.Apply("hook", EditorCorpus.SetIndex(EditorCorpus.PlayerHurt.Id, 7));
        session.Undo();

        Assert.Equal(before, probe.Calls);
    }

    [Fact]
    public async Task Refresh_asks_again_about_the_text_as_it_is_now()
    {
        var (_, settings) = await CreateAsync(Blank() with { TargetDirectory = Folder("game") });
        var folder = _temp.Combine("late");
        settings.GameFolder = folder;
        settings.OxideCorePath = Path.Combine("lib", _coreName);
        settings.Refresh();
        Assert.Equal("Folder does not exist.", settings.GameFolderError);

        // The user creates the folder and copies the file where the error said; nothing else happens in the editor.
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllBytes(Path.Combine(folder, "lib", _coreName), [0]);
        Assert.Equal("Folder does not exist.", settings.GameFolderError); // Still the old answer until asked.
        settings.Refresh();

        Assert.Null(settings.GameFolderError);
        Assert.Null(settings.OxideCorePathError);
        Assert.False(settings.HasErrors);

        File.Delete(Path.Combine(folder, "lib", _coreName));
        settings.Refresh();
        Assert.Equal("Oxide.Core.dll was not found there.", settings.OxideCorePathError);
    }

    [Fact]
    public async Task Refresh_does_not_change_the_project_or_discard_text()
    {
        var (session, settings) = await CreateAsync();
        settings.GameFolder = _temp.Combine("typed");

        settings.Refresh();

        Assert.False(session.CanUndo);
        Assert.Equal(_temp.Combine("typed"), settings.GameFolder);
    }

    // ------------------------------------------------------------------------------------------------------------------------ default Oxide.Core

    [Fact]
    public async Task Oxide_core_is_suggested_from_the_game_folder()
    {
        var (session, settings) = await CreateAsync();
        var folder = Folder("game", withOxideCore: true);
        var before = session.Project;
        using var run = new PatchRunViewModel(session, new FakePatchRunner(), new FakeDialogService(), new FakeGameAssemblyService());
        Assert.NotNull(run.DisabledReason);

        settings.GameFolder = folder;
        Assert.True(settings.Commit());

        // Null already means "Oxide.Core.dll in the game folder": nothing more is written, there is no error, and the run is enabled.
        Assert.Equal(before with { TargetDirectory = folder }, session.Project);
        Assert.Null(session.Project.OxideCorePath);
        Assert.Null(settings.OxideCorePathError);
        Assert.Equal(string.Empty, settings.OxideCorePath);
        Assert.Null(run.DisabledReason);
        Assert.True(run.RunCommand.CanExecute(null));
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task A_game_folder_without_Oxide_Core_keeps_the_run_disabled()
    {
        var (session, settings) = await CreateAsync();
        using var run = new PatchRunViewModel(session, new FakePatchRunner(), new FakeDialogService(), new FakeGameAssemblyService());

        settings.GameFolder = Folder("game");
        Assert.True(settings.Commit());

        Assert.Equal("Set the Oxide.Core.dll path in Project settings.", run.DisabledReason);
    }

    [Fact]
    public async Task A_game_folder_change_does_not_touch_the_Oxide_Core_path()
    {
        var relative = Path.Combine("lib", _coreName);
        var (session, settings) = await CreateAsync(Blank() with { OxideCorePath = relative });

        settings.GameFolder = Folder("game", withOxideCore: true);
        Assert.True(settings.Commit());

        Assert.Equal(relative, session.Project.OxideCorePath);
    }

    // ------------------------------------------------------------------------------------------------------------------------ pending edits

    [Fact]
    public async Task HasPendingEdits_follows_the_text_and_clears_when_it_is_committed_or_reloaded()
    {
        var (session, settings) = await CreateAsync();
        var changes = new List<string?>();
        settings.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.False(settings.HasPendingEdits);

        settings.Name = "Renamed";
        Assert.True(settings.HasPendingEdits);
        Assert.Contains(nameof(ProjectSettingsViewModel.HasPendingEdits), changes);
        Assert.True(settings.Commit());
        Assert.False(settings.HasPendingEdits);

        settings.Name = "Typed again";
        Assert.True(settings.HasPendingEdits);
        Assert.True(session.Undo()); // The project changes under the text: it is reloaded, the typed text is gone.
        Assert.False(settings.HasPendingEdits);
        Assert.Equal("Corpus", settings.Name);

        settings.Name = "Corpus";
        Assert.False(settings.HasPendingEdits);
    }

    [Fact]
    public async Task Text_that_is_only_another_spelling_of_the_stored_value_is_not_pending()
    {
        var (_, settings) = await CreateAsync(Blank() with { TargetDirectory = @"C:\Game\Managed" });

        settings.Name = "Corpus  ";
        settings.GameFolder = @"C:\Game\Managed ";
        settings.OxideCorePath = _coreName;
        Assert.False(settings.HasPendingEdits);
        Assert.False(settings.Commit());
    }

    [Fact]
    public async Task A_value_that_cannot_be_applied_stays_pending_after_a_commit()
    {
        var (_, settings) = await CreateAsync(Blank() with { TargetDirectory = Folder("game") });

        settings.OxideCorePath = Path.Combine("lib", _coreName); // not in the game folder
        Assert.True(settings.HasPendingEdits);
        Assert.False(settings.Commit());
        Assert.Equal("Oxide.Core.dll was not found there.", settings.OxideCorePathError);
        Assert.True(settings.HasPendingEdits);

        settings.OxideCorePath = string.Empty;
        Assert.False(settings.HasPendingEdits);
        Assert.Null(settings.OxideCorePathError);

        settings.Name = string.Empty;
        Assert.True(settings.HasPendingEdits);
        Assert.False(settings.Commit());
        Assert.True(settings.HasPendingEdits);
    }

    private async Task<(ProjectSession Session, ProjectSettingsViewModel Settings)> CreateAsync(Project project, string folder)
    {
        var session = await EditorCorpus.OpenAsync(_temp, project, folder, Token);

        return (session, new ProjectSettingsViewModel(session, (description, edit) => Apply(session, description, edit), _picker));
    }

    // ------------------------------------------------------------------------------------------------------------------------ pickers

    [Fact]
    public async Task Browsing_for_the_game_folder_sets_and_commits_it()
    {
        var (session, settings) = await CreateAsync();
        var folder = Folder("game", withOxideCore: true);
        _picker.Answer(folder);

        await settings.BrowseGameFolderCommand.ExecuteAsync(null);

        Assert.Equal(folder, settings.GameFolder);
        Assert.Equal(folder, session.Project.TargetDirectory);
        Assert.Null(session.Project.OxideCorePath);
        Assert.Equal("folder", Assert.Single(_picker.Calls).Kind);

        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task A_cancelled_folder_picker_changes_nothing()
    {
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = @"C:\Game\Managed" });
        _picker.Answer(null);

        await settings.BrowseGameFolderCommand.ExecuteAsync(null);

        Assert.Equal(@"C:\Game\Managed", settings.GameFolder);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task Browsing_for_Oxide_Core_commits_the_path_relative_to_the_game_folder()
    {
        var folder = Folder("game");
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        var core = Path.Combine(folder, "lib", _coreName);
        File.WriteAllBytes(core, [0]);
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = folder });
        _picker.Answer(core);

        await settings.BrowseOxideCoreCommand.ExecuteAsync(null);

        var relative = Path.Combine("lib", _coreName);
        Assert.Equal(relative, settings.OxideCorePath);
        Assert.Equal(relative, session.Project.OxideCorePath);
        var call = Assert.Single(_picker.Calls);
        Assert.Equal("open", call.Kind);
        Assert.Contains(call.Filters!, filter => filter.Pattern.Contains(_coreName, StringComparison.Ordinal));
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task Browsing_for_an_Oxide_Core_outside_the_game_folder_applies_nothing_and_shows_the_error()
    {
        var folder = Folder("game");
        var elsewhere = Path.Combine(Folder("oxide", withOxideCore: true), _coreName);
        var (session, settings) = await CreateAsync(Blank() with { TargetDirectory = folder });
        _picker.Answer(elsewhere);

        await settings.BrowseOxideCoreCommand.ExecuteAsync(null);

        Assert.Equal("Oxide.Core.dll must be inside the game folder (copy it there).", settings.OxideCorePathError);
        Assert.False(session.CanUndo);
        Assert.Null(session.Project.OxideCorePath);
    }

    [Fact]
    public async Task A_cancelled_Oxide_Core_picker_changes_nothing()
    {
        var (session, settings) = await CreateAsync();
        _picker.Answer(null);

        await settings.BrowseOxideCoreCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, settings.OxideCorePath);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task Pickers_do_not_run_twice_at_once()
    {
        var (_, settings) = await CreateAsync();
        var gate = new TaskCompletionSource();
        _picker.Gate = gate.Task;
        var folder = Folder("game");
        _picker.Answer(folder);

        var first = settings.BrowseOxideCoreCommand.ExecuteAsync(null);
        var second = settings.BrowseOxideCoreCommand.ExecuteAsync(null);
        await second;
        Assert.Single(_picker.Calls);
        Assert.False(settings.BrowseOxideCoreCommand.CanExecute(null));
        Assert.False(settings.BrowseGameFolderCommand.CanExecute(null));

        gate.SetResult();
        await first;
        Assert.True(settings.BrowseOxideCoreCommand.CanExecute(null));
    }

    // ------------------------------------------------------------------------------------------------------------------------ following the session

    [Fact]
    public async Task An_edit_from_elsewhere_reloads_and_discards_pending_text()
    {
        var (session, settings) = await CreateAsync();
        settings.GameFolder = Folder("typed");

        session.Apply("rename", project => project with { Name = "Elsewhere" });

        Assert.Equal("Elsewhere", settings.Name);
        Assert.Equal(string.Empty, settings.GameFolder);
        Assert.False(settings.HasErrors);
    }

    [Fact]
    public async Task An_edit_that_leaves_the_settings_alone_keeps_the_pending_text()
    {
        var (session, settings) = await CreateAsync();
        var typed = _temp.Combine("not-yet");
        settings.GameFolder = typed;
        settings.Refresh();

        session.Apply("hook", EditorCorpus.SetIndex(EditorCorpus.PlayerHurt.Id, 7));

        Assert.Equal(typed, settings.GameFolder);
        Assert.Equal("Folder does not exist.", settings.GameFolderError);
    }

    [Fact]
    public async Task A_save_keeps_the_pending_text()
    {
        var (session, settings) = await CreateAsync();
        settings.Name = "Typed";

        await session.SaveAsync(Token);

        Assert.Equal("Typed", settings.Name);
    }

    [Fact]
    public async Task Undo_of_a_settings_edit_reloads_the_fields()
    {
        var (session, settings) = await CreateAsync();
        settings.Name = "Renamed";
        Assert.True(settings.Commit());

        session.Undo();
        Assert.Equal("Corpus", settings.Name);

        session.Redo();
        Assert.Equal("Renamed", settings.Name);
    }

    [Fact]
    public async Task Dispose_stops_following_the_session()
    {
        var (session, settings) = await CreateAsync();
        settings.Dispose();
        settings.Dispose();

        session.Apply("rename", project => project with { Name = "Elsewhere" });

        Assert.Equal("Corpus", settings.Name);
        Assert.False(settings.Commit());
    }

    [Fact]
    public async Task Constructor_rejects_null_arguments()
    {
        var session = await EditorCorpus.OpenAsync(_temp, Blank(), ct: Token);

        Assert.Throws<ArgumentNullException>(() => new ProjectSettingsViewModel(null!, (_, _) => true, _picker));
        Assert.Throws<ArgumentNullException>(() => new ProjectSettingsViewModel(session, null!, _picker));
        Assert.Throws<ArgumentNullException>(() => new ProjectSettingsViewModel(session, (_, _) => true, null!));
    }
}
