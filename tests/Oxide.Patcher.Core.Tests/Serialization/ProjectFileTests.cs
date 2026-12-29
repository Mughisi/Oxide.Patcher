using System.Text;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Projects;
using Xunit;

namespace Oxide.Patcher.Serialization;

public sealed class ProjectFileTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string PathOf(params string[] parts) => _temp.Combine(parts);

    private async Task SaveLayer(string relativePath, Layer layer)
    {
        await new OpjLayerStore(PathOf(relativePath)).SaveAsync(layer, Token);
    }

    private static Layer Named(string name, LayerRole role = LayerRole.Base, bool readOnly = false) =>
        OpjSamples.Layer() with { Name = name, Role = role, ReadOnly = readOnly };

    [Fact]
    public async Task Project_file_resolves_relative_layer_paths_and_target_directory()
    {
        Directory.CreateDirectory(PathOf("Managed"));
        await SaveLayer(System.IO.Path.Combine("layers", "base.opj"), Named("base", LayerRole.Custom));
        await SaveLayer("custom.opj", Named("custom", LayerRole.Custom));
        var projectPath = PathOf("Rust.opproj");
        await File.WriteAllTextAsync(
            projectPath,
            """
            {
              "schema": 1,
              "name": "Rust",
              "targetDirectory": "Managed",
              "oxideCore": "Oxide.Core.dll",
              "layers": [
                { "path": "layers/base.opj", "role": "Base", "readOnly": true },
                { "path": "custom.opj", "role": "Custom", "readOnly": false }
              ]
            }
            """,
            Token);

        var (project, diagnostics) = await ProjectFile.LoadAsync(projectPath, Token);

        Assert.Empty(diagnostics);
        Assert.NotNull(project);
        Assert.Equal("Rust", project.Name);
        Assert.Equal(PathOf("Managed"), project.TargetDirectory);
        Assert.Equal("Oxide.Core.dll", project.OxideCorePath);
        Assert.Equal(["base", "custom"], project.Layers.Select(static l => l.Name));
        Assert.Equal([LayerRole.Base, LayerRole.Custom], project.Layers.Select(static l => l.Role));
        Assert.Equal([true, false], project.Layers.Select(static l => l.ReadOnly));
        Assert.Equal(OpjSamples.Layer().Manifests, project.Layers[1].Manifests);
    }

    [Fact]
    public async Task Verify_when_patching_is_on_by_default_and_is_not_written()
    {
        var project = new Project("P", string.Empty, null, [Named("base")]);
        Assert.True(project.VerifyWhenPatching);
        var projectPath = PathOf("p.opproj");

        await ProjectFile.SaveAsync(projectPath, project, Token);

        Assert.DoesNotContain("verifyWhenPatching", await File.ReadAllTextAsync(projectPath, Token), StringComparison.Ordinal);
        var (loaded, diagnostics) = await ProjectFile.LoadAsync(projectPath, Token);
        Assert.Empty(diagnostics);
        Assert.True(loaded!.VerifyWhenPatching);
    }

    [Fact]
    public async Task Verify_when_patching_off_survives_a_save_and_a_load()
    {
        var on = new Project("P", string.Empty, null, [Named("base")]);
        var off = on with { VerifyWhenPatching = false };
        Assert.NotEqual(on, off);
        Assert.NotEqual(on.GetHashCode(), off.GetHashCode());
        var projectPath = PathOf("p.opproj");

        await ProjectFile.SaveAsync(projectPath, off, Token);

        Assert.Contains("\"verifyWhenPatching\": false", await File.ReadAllTextAsync(projectPath, Token), StringComparison.Ordinal);
        var (loaded, diagnostics) = await ProjectFile.LoadAsync(projectPath, Token);
        Assert.Empty(diagnostics);
        Assert.False(loaded!.VerifyWhenPatching);
    }

    [Theory]
    [InlineData("\"no\"")]
    [InlineData("0")]
    public async Task A_project_file_whose_verifyWhenPatching_is_not_a_bool_is_reported_and_loads_with_it_on(string value)
    {
        var projectPath = PathOf("p.opproj");
        await File.WriteAllTextAsync(projectPath, $$"""{ "schema": 1, "name": "P", "targetDirectory": "", "verifyWhenPatching": {{value}}, "layers": [] }""", Token);

        var (project, diagnostics) = await ProjectFile.LoadAsync(projectPath, Token);

        Assert.NotNull(project);
        Assert.True(project.VerifyWhenPatching);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidProjectFile, diagnostic.Code);
        Assert.Equal(Severity.Warning, diagnostic.Severity);
        Assert.Contains("verifyWhenPatching", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(1, diagnostic.Line);
    }

    [Fact]
    public async Task Layer_paths_may_use_backslashes_and_point_outside_the_project_directory()
    {
        await SaveLayer(System.IO.Path.Combine("shared", "base.opj"), Named("base"));
        Directory.CreateDirectory(PathOf("proj"));
        var projectPath = PathOf("proj", "p.opproj");
        await File.WriteAllTextAsync(
            projectPath,
            """{ "schema": 1, "name": "P", "targetDirectory": "", "layers": [ { "path": "..\\shared\\base.opj", "role": "Base", "readOnly": false } ] }""",
            Token);

        var (project, diagnostics) = await ProjectFile.LoadAsync(projectPath, Token);

        // The shared base layer usually lives in another clone, so it loads; the Warning lets a front end ask the user to trust it.
        var warning = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.LayerPathOutsideProject, warning.Code);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Contains("layer path leaves the project folder: ..\\shared\\base.opj", warning.Message, StringComparison.Ordinal);
        Assert.Equal(1, warning.Line);
        Assert.Equal("base", Assert.Single(project!.Layers).Name);
    }

    [Fact]
    public async Task Diagnostics_name_the_file_their_line_and_column_point_into()
    {
        await File.WriteAllTextAsync(PathOf("broken.opj"), "{ \"schema\": 2,\n  nope }", Token);
        var projectPath = PathOf("p.opproj");
        await File.WriteAllTextAsync(
            projectPath,
            """
            { "schema": 1, "name": "P",
              "layers": [ { "path": "broken.opj" }, { "path": "settings.json" } ] }
            """,
            Token);

        var document = await ProjectFile.LoadDocumentAsync(projectPath, Token);

        var inLayer = Assert.Single(document.Diagnostics, static d => d.Code == DiagnosticCodes.MalformedJson);
        Assert.NotNull(inLayer.Line);
        Assert.Equal(PathOf("broken.opj"), inLayer.Source);
        var inProject = Assert.Single(document.Diagnostics, static d => d.Code == DiagnosticCodes.InvalidProjectFile);
        Assert.Equal(2, inProject.Line);
        Assert.Equal(System.IO.Path.GetFullPath(projectPath), inProject.Source);

        var direct = await new OpjLayerStore(PathOf("broken.opj")).LoadAsync(Token);
        Assert.Equal(PathOf("broken.opj"), Assert.Single(direct.Diagnostics).Source);
    }

    [Theory]
    [InlineData("\\\\host\\share\\base.opj")]
    [InlineData("//host/share/base.opj")]
    [InlineData("\\\\?\\C:\\base.opj")]
    [InlineData("\\\\.\\C:\\base.opj")]
    [InlineData("\\??\\C:\\base.opj")]
    [InlineData("/\\host\\base.opj")]
    public async Task A_network_or_device_layer_path_is_not_loaded_but_kept_and_written_back(string path)
    {
        var projectPath = PathOf("p.opproj");
        var json = System.Text.Json.JsonSerializer.Serialize(path);
        await File.WriteAllTextAsync(projectPath, $$"""{ "schema": 1, "name": "P", "layers": [ { "path": {{json}}, "role": "Base" } ] }""", Token);

        var document = await ProjectFile.LoadDocumentAsync(projectPath, Token);

        Assert.Empty(document.Project!.Layers);
        var entry = Assert.Single(document.UnresolvedEntries);
        var warning = Assert.Single(document.Diagnostics);
        Assert.Equal(DiagnosticCodes.NetworkLayerPathRefused, warning.Code);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Contains(entry.Path, warning.Message, StringComparison.Ordinal);

        await ProjectFile.SaveAsync(projectPath, document, Token);

        Assert.Equal(entry, Assert.Single((await ProjectFile.LoadDocumentAsync(projectPath, Token)).UnresolvedEntries));
    }

    [Theory]
    [InlineData("\\\\host\\share\\Managed")]
    [InlineData("//host/share/Managed")]
    [InlineData("\\\\?\\C:\\Managed")]
    [InlineData("\\\\.\\C:\\Managed")]
    [InlineData("\\??\\C:\\Managed")]
    [InlineData("/\\host\\Managed")]
    public async Task A_network_or_device_target_directory_is_not_probed_but_kept_and_reported(string target)
    {
        if (!OperatingSystem.IsWindows() && target.StartsWith('\\'))
        {
            Assert.Skip("a backslash-led path is an ordinary relative name on this OS");
        }

        var projectPath = PathOf("net.opproj");
        var json = System.Text.Json.JsonSerializer.Serialize(target);
        await File.WriteAllTextAsync(projectPath, $$"""{ "schema": 1, "name": "N", "targetDirectory": {{json}}, "layers": [] }""", Token);

        var (project, diagnostics) = await ProjectFile.LoadAsync(projectPath, Token);

        Assert.NotNull(project);
        Assert.Contains("Managed", project.TargetDirectory, StringComparison.Ordinal);
        var warning = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.NetworkLayerPathRefused, warning.Code);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Contains("Managed", warning.Message, StringComparison.Ordinal);

        // OXP1011 is only ever raised by Directory.Exists, so its absence proves that the path was never touched (opening a UNC path on
        // Windows sends the user's credentials to that host).
        Assert.DoesNotContain(diagnostics, static d => d.Code == DiagnosticCodes.TargetDirectoryMissing);
    }

    [Fact]
    public async Task A_v1_opj_opened_as_a_project_with_a_network_target_directory_is_not_probed_either()
    {
        var v1 = OpjSamples.V1Fixture.Replace("D:\\\\Servers\\\\Rust\\\\Managed", "//host/share/Managed", StringComparison.Ordinal);
        Assert.NotEqual(OpjSamples.V1Fixture, v1);
        var v1Path = PathOf("Net.opj");
        await File.WriteAllTextAsync(v1Path, v1, Token);

        var (project, diagnostics) = await ProjectFile.LoadAsync(v1Path, Token);

        Assert.Equal("//host/share/Managed", project!.TargetDirectory);
        Assert.Equal(DiagnosticCodes.NetworkLayerPathRefused, Assert.Single(diagnostics).Code);
    }

    [Fact]
    public async Task A_device_target_directory_is_probed_only_when_the_option_allows_network_paths()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("\\\\?\\ device paths only exist on Windows");
        }

        var existing = "\\\\?\\" + System.IO.Path.GetFullPath(PathOf("."));
        var projectPath = PathOf("dev.opproj");
        await File.WriteAllTextAsync(
            projectPath,
            $$"""{ "schema": 1, "name": "D", "targetDirectory": {{System.Text.Json.JsonSerializer.Serialize(existing)}}, "layers": [] }""",
            Token);

        var refused = await ProjectFile.LoadAsync(projectPath, Token);
        var allowed = await ProjectFile.LoadAsync(projectPath, new ProjectLoadOptions { AllowNetworkLayerPaths = true }, Token);

        Assert.Equal(DiagnosticCodes.NetworkLayerPathRefused, Assert.Single(refused.Diagnostics).Code);
        Assert.Empty(allowed.Diagnostics);
    }

    [Fact]
    public async Task A_device_layer_path_loads_and_saves_when_the_option_allows_network_paths()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("\\\\?\\ device paths only exist on Windows");
        }

        await SaveLayer("custom.opj", Named("custom", LayerRole.Custom));
        var devicePath = "\\\\?\\" + PathOf("custom.opj");
        var projectPath = PathOf("p.opproj");
        await File.WriteAllTextAsync(
            projectPath,
            $$"""{ "schema": 1, "name": "P", "layers": [ { "path": {{System.Text.Json.JsonSerializer.Serialize(devicePath)}}, "role": "Custom" } ] }""",
            Token);
        var options = new ProjectLoadOptions { AllowNetworkLayerPaths = true };

        var document = await ProjectFile.LoadDocumentAsync(projectPath, options, Token);

        Assert.Equal("custom", Assert.Single(document.Project!.Layers).Name);
        Assert.DoesNotContain(document.Diagnostics, static d => d.Code == DiagnosticCodes.NetworkLayerPathRefused);
        var edited = document with { Project = document.Project with { Layers = [document.Project.Layers[0] with { Manifests = [] }] } };

        await Assert.ThrowsAsync<ArgumentException>(async () => await ProjectFile.SaveAsync(projectPath, edited, Token));
        Assert.NotEmpty((await new OpjLayerStore(PathOf("custom.opj")).LoadAsync(Token)).Layer!.Manifests);

        await ProjectFile.SaveAsync(projectPath, edited, options, Token);

        Assert.Empty((await new OpjLayerStore(PathOf("custom.opj")).LoadAsync(Token)).Layer!.Manifests);
    }

    [Fact]
    public async Task Saving_refuses_a_hand_built_layer_path_that_is_not_an_opj_file_or_is_a_network_path_before_writing_anything()
    {
        var settings = PathOf("settings.json");
        await File.WriteAllTextAsync(settings, "{}", Token);
        var projectPath = PathOf("p.opproj");
        var project = new Project("P", string.Empty, null, [Named("custom", LayerRole.Custom)]);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await ProjectFile.SaveAsync(projectPath, new ProjectDocument(project, ["settings.json"], [], []), Token));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await ProjectFile.SaveAsync(projectPath, new ProjectDocument(project, ["\\\\host\\share\\custom.opj"], [], []), Token));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await ProjectFile.SaveAsync(projectPath, new ProjectDocument(project, ["//host/share/custom.opj"], [], []), Token));

        Assert.Equal("{}", await File.ReadAllTextAsync(settings, Token));
        Assert.False(File.Exists(projectPath));

        // A read-only layer is never written, so its network path is only stored.
        var readOnly = project with { Layers = [Named("base", LayerRole.Base, readOnly: true)] };
        await ProjectFile.SaveAsync(projectPath, new ProjectDocument(readOnly, ["//host/share/base.opj"], [], []), Token);
        Assert.True(File.Exists(projectPath));
    }

    [Fact]
    public async Task Windows_style_target_directory_on_Linux_is_normalised_or_reported()
    {
        var projectPath = PathOf("Win.opproj");
        await File.WriteAllTextAsync(
            projectPath,
            """{ "schema": 1, "name": "Win", "targetDirectory": "Z:\\NoSuch\\Managed", "layers": [] }""",
            Token);

        var (project, diagnostics) = await ProjectFile.LoadAsync(projectPath, Token);

        Assert.NotNull(project);
        Assert.Equal("Z:\\NoSuch\\Managed", project.TargetDirectory);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.TargetDirectoryMissing, diagnostic.Code);
        Assert.Equal(Severity.Warning, diagnostic.Severity);
        Assert.Contains("Z:\\NoSuch\\Managed", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_relative_target_directory_that_does_not_exist_is_resolved_and_reported()
    {
        var projectPath = PathOf("Rel.opproj");
        await File.WriteAllTextAsync(projectPath, """{ "schema": 1, "name": "Rel", "targetDirectory": "NoSuch/Managed", "layers": [] }""", Token);

        var (project, diagnostics) = await ProjectFile.LoadAsync(projectPath, Token);

        Assert.Equal(System.IO.Path.GetFullPath(PathOf("NoSuch", "Managed")), project!.TargetDirectory);
        Assert.Equal(DiagnosticCodes.TargetDirectoryMissing, Assert.Single(diagnostics).Code);
    }

    [Fact]
    public async Task An_empty_target_directory_is_not_reported()
    {
        var projectPath = PathOf("Empty.opproj");
        await File.WriteAllTextAsync(projectPath, """{ "schema": 1, "name": "E", "layers": [] }""", Token);

        var (project, diagnostics) = await ProjectFile.LoadAsync(projectPath, Token);

        Assert.Empty(diagnostics);
        Assert.Equal(string.Empty, project!.TargetDirectory);
    }

    [Fact]
    public async Task A_missing_layer_file_is_reported_and_the_other_layers_still_load()
    {
        await SaveLayer("good.opj", Named("good"));
        var projectPath = PathOf("p.opproj");
        await File.WriteAllTextAsync(
            projectPath,
            """{ "schema": 1, "name": "P", "targetDirectory": "", "layers": [ { "path": "gone.opj" }, { "path": "good.opj" } ] }""",
            Token);

        var (project, diagnostics) = await ProjectFile.LoadAsync(projectPath, Token);

        Assert.Equal(["good"], project!.Layers.Select(static l => l.Name));
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.FileNotFound, diagnostic.Code);
        Assert.Contains("gone.opj", diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ nope")]
    [InlineData("[]")]
    [InlineData("""{ "schema": 1, "name": "P", "layers": 5 }""")]
    [InlineData("""{ "schema": 1, "name": "P", "layers": [ 5, { } ] }""")]
    [InlineData("""{ "schema": 9, "name": "P", "layers": [] }""")]
    [InlineData("""{ "schema": 1, "name": "P", "layers": [ { "path": "a\u0000b" } ] }""")]
    [InlineData("""{ "schema": 1, "name": "P", "targetDirectory": "x\u0000", "layers": [] }""")]
    public async Task A_damaged_project_file_gives_diagnostics_and_never_throws(string content)
    {
        var projectPath = PathOf("bad.opproj");
        await File.WriteAllTextAsync(projectPath, content, Token);

        var (_, diagnostics) = await ProjectFile.LoadAsync(projectPath, Token);

        Assert.Contains(diagnostics, static d => d.Severity == Severity.Error);
    }

    [Fact]
    public async Task The_entries_a_save_would_not_keep_are_told_apart_from_the_ones_it_keeps()
    {
        await SaveLayer("base.opj", Named("base"));
        var projectPath = PathOf("p.opproj");
        await File.WriteAllTextAsync(projectPath, """{ "schema": 1, "name": "P", "layers": [ { "path": "base.opj" }, 5, { "path": "gone.opj" } ] }""", Token);

        var document = await ProjectFile.LoadDocumentAsync(projectPath, Token);

        var skipped = Assert.Single(document.SkippedEntries);
        Assert.Equal(System.IO.Path.GetFullPath(projectPath), skipped.Source);
        Assert.Contains(skipped, document.Diagnostics);
        Assert.Equal("gone.opj", Assert.Single(document.UnresolvedEntries).Path);
    }

    [Fact]
    public async Task A_missing_project_file_gives_a_diagnostic()
    {
        var (project, diagnostics) = await ProjectFile.LoadAsync(PathOf("nope.opproj"), Token);

        Assert.Null(project);
        Assert.Equal(DiagnosticCodes.FileNotFound, Assert.Single(diagnostics).Code);
    }

    [Fact]
    public async Task Saving_and_loading_a_project_returns_an_equal_project()
    {
        Directory.CreateDirectory(PathOf("Managed"));
        var project = new Project(
            "Rust",
            PathOf("Managed"),
            "Oxide.Core.dll",
            [Named("base"), Named("custom")]);
        var projectPath = PathOf("Rust.opproj");

        await ProjectFile.SaveAsync(projectPath, project, Token);
        var (loaded, diagnostics) = await ProjectFile.LoadAsync(projectPath, Token);

        Assert.Empty(diagnostics);
        Assert.Equal(project, loaded);
        Assert.True(File.Exists(PathOf("base.opj")));
        Assert.True(File.Exists(PathOf("custom.opj")));
    }

    [Fact]
    public async Task The_exact_text_of_a_project_file_is_pinned_and_a_target_below_the_project_is_written_relative()
    {
        Directory.CreateDirectory(PathOf("Managed"));
        var project = new Project("Rust", PathOf("Managed"), null, [Named("base", LayerRole.Base, readOnly: true)]);
        var projectPath = PathOf("Rust.opproj");

        await ProjectFile.SaveAsync(projectPath, project, Token);

        const string Expected = """
            {
              "schema": 1,
              "name": "Rust",
              "targetDirectory": "Managed",
              "layers": [
                {
                  "path": "base.opj",
                  "readOnly": true
                }
              ]
            }

            """;
        Assert.Equal(Expected.ReplaceLineEndings("\n"), await File.ReadAllTextAsync(projectPath, Token));
    }

    [Fact]
    public async Task Saving_is_deterministic_and_keeps_a_bak_of_the_previous_project_file()
    {
        var project = new Project("Rust", "Z:\\NoSuch\\Managed", null, [Named("base")]);
        var projectPath = PathOf("Rust.opproj");

        await ProjectFile.SaveAsync(projectPath, project, Token);
        var first = await File.ReadAllBytesAsync(projectPath, Token);
        await ProjectFile.SaveAsync(projectPath, project with { Name = "Renamed" }, Token);
        await ProjectFile.SaveAsync(projectPath, project, Token);

        Assert.Equal(first, await File.ReadAllBytesAsync(projectPath, Token));
        Assert.DoesNotContain((byte)'\r', first);
        Assert.False(first.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
        Assert.True(File.Exists(projectPath + ".bak"));
        Assert.Contains("Z:\\\\NoSuch\\\\Managed", Encoding.UTF8.GetString(first), StringComparison.Ordinal);
    }

    private async Task<string> WriteProjectWithTwoLayers()
    {
        await SaveLayer(System.IO.Path.Combine("layers", "base.opj"), Named("base", LayerRole.Base, readOnly: true));
        await SaveLayer("custom.opj", Named("custom", LayerRole.Custom));
        var projectPath = PathOf("Rust.opproj");
        await File.WriteAllTextAsync(
            projectPath,
            """
            {
              "schema": 1,
              "name": "Rust",
              "targetDirectory": "",
              "layers": [
                { "path": "layers/base.opj", "readOnly": true },
                { "path": "custom.opj", "readOnly": false }
              ]
            }
            """,
            Token);

        return projectPath;
    }

    private string[] AllFiles() =>
        [.. Directory.GetFiles(_temp.Path, "*", SearchOption.AllDirectories).Select(f => System.IO.Path.GetRelativePath(_temp.Path, f).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task Loading_then_saving_a_project_document_leaves_layer_paths_and_layer_bytes_unchanged()
    {
        var projectPath = await WriteProjectWithTwoLayers();
        var baseBefore = await File.ReadAllBytesAsync(PathOf("layers", "base.opj"), Token);
        var customBefore = await File.ReadAllBytesAsync(PathOf("custom.opj"), Token);
        var filesBefore = AllFiles();

        var document = await ProjectFile.LoadDocumentAsync(projectPath, Token);
        Assert.Empty(document.Diagnostics);
        Assert.Equal(["layers/base.opj", "custom.opj"], document.LayerPaths);
        Assert.Empty(document.UnresolvedEntries);
        await ProjectFile.SaveAsync(projectPath, document, Token);

        Assert.Equal(baseBefore, await File.ReadAllBytesAsync(PathOf("layers", "base.opj"), Token));
        Assert.Equal(customBefore, await File.ReadAllBytesAsync(PathOf("custom.opj"), Token));
        Assert.Equal(filesBefore.Concat(["Rust.opproj.bak"]).Order(StringComparer.Ordinal), AllFiles());
        var reloaded = await ProjectFile.LoadDocumentAsync(projectPath, Token);
        Assert.Equal(["layers/base.opj", "custom.opj"], reloaded.LayerPaths);
        Assert.Equal(document.Project, reloaded.Project);
    }

    [Fact]
    public async Task A_read_only_layer_with_a_path_is_never_rewritten_but_an_edited_editable_one_is_written_in_place()
    {
        var projectPath = await WriteProjectWithTwoLayers();
        var baseBefore = await File.ReadAllBytesAsync(PathOf("layers", "base.opj"), Token);
        var document = await ProjectFile.LoadDocumentAsync(projectPath, Token);
        var edited = document.Project! with
        {
            Layers = [document.Project.Layers[0] with { Manifests = [] }, document.Project.Layers[1] with { Manifests = [] }]
        };

        await ProjectFile.SaveAsync(projectPath, document with { Project = edited }, Token);

        Assert.Equal(baseBefore, await File.ReadAllBytesAsync(PathOf("layers", "base.opj"), Token));
        var custom = await new OpjLayerStore(PathOf("custom.opj")).LoadAsync(Token);
        Assert.Empty(custom.Layer!.Manifests);
        Assert.False(File.Exists(PathOf("base.opj")));
    }

    [Fact]
    public async Task An_unresolved_layer_entry_survives_a_save_in_its_original_position()
    {
        await SaveLayer("good.opj", Named("good"));
        var projectPath = PathOf("p.opproj");
        await File.WriteAllTextAsync(
            projectPath,
            """{ "schema": 1, "name": "P", "targetDirectory": "", "layers": [ { "path": "gone/base.opj", "role": "Custom", "readOnly": true }, { "path": "good.opj" } ] }""",
            Token);
        var document = await ProjectFile.LoadDocumentAsync(projectPath, Token);
        Assert.Equal(DiagnosticCodes.FileNotFound, Assert.Single(document.Diagnostics).Code);
        var unresolved = Assert.Single(document.UnresolvedEntries);
        Assert.Equal(new LayerEntry("gone/base.opj", LayerRole.Custom, true, 0), unresolved);

        await ProjectFile.SaveAsync(projectPath, document, Token);

        var reloaded = await ProjectFile.LoadDocumentAsync(projectPath, Token);
        Assert.Equal(new LayerEntry("gone/base.opj", LayerRole.Custom, true, 0), Assert.Single(reloaded.UnresolvedEntries));
        Assert.Equal(["good"], reloaded.Project!.Layers.Select(static l => l.Name));
        Assert.Equal(["good.opj"], reloaded.LayerPaths);
        Assert.False(Directory.Exists(PathOf("gone")));
    }

    [Fact]
    public async Task Files_with_a_role_still_load_and_are_written_without_it()
    {
        await File.WriteAllTextAsync(PathOf("custom.opj"), """{ "schema": 2, "layer": { "name": "custom", "role": "Custom", "readOnly": false }, "manifests": [] }""", Token);
        var projectPath = PathOf("p.opproj");
        await File.WriteAllTextAsync(
            projectPath,
            """{ "schema": 1, "name": "P", "targetDirectory": "", "layers": [ { "path": "custom.opj", "role": "Custom", "readOnly": false } ] }""",
            Token);

        var document = await ProjectFile.LoadDocumentAsync(projectPath, Token);
        Assert.Empty(document.Diagnostics);
        Assert.Equal("custom", Assert.Single(document.Project!.Layers).Name);

        await ProjectFile.SaveAsync(projectPath, document, Token);

        Assert.DoesNotContain("role", await File.ReadAllTextAsync(projectPath, Token), StringComparison.Ordinal);
        Assert.DoesNotContain("role", await File.ReadAllTextAsync(PathOf("custom.opj"), Token), StringComparison.Ordinal);
        Assert.Empty((await ProjectFile.LoadDocumentAsync(projectPath, Token)).Diagnostics);
    }

    [Fact]
    public async Task An_unresolved_entry_keeps_the_role_it_was_written_with()
    {
        await SaveLayer("good.opj", Named("good"));
        var projectPath = PathOf("p.opproj");
        await File.WriteAllTextAsync(
            projectPath,
            """{ "schema": 1, "name": "P", "targetDirectory": "", "layers": [ { "path": "gone.opj", "role": "Custom" }, { "path": "good.opj", "role": "Custom" } ] }""",
            Token);
        var document = await ProjectFile.LoadDocumentAsync(projectPath, Token);

        await ProjectFile.SaveAsync(projectPath, document, Token);

        const string Expected = """
            {
              "schema": 1,
              "name": "P",
              "targetDirectory": "",
              "layers": [
                {
                  "path": "gone.opj",
                  "role": "Custom"
                },
                {
                  "path": "good.opj",
                  "readOnly": false
                }
              ]
            }

            """;
        Assert.Equal(Expected.ReplaceLineEndings("\n"), await File.ReadAllTextAsync(projectPath, Token));
    }

    [Fact]
    public async Task A_new_layer_without_a_path_gets_the_name_convention_while_existing_layers_keep_their_paths()
    {
        var projectPath = await WriteProjectWithTwoLayers();
        var document = await ProjectFile.LoadDocumentAsync(projectPath, Token);
        var project = document.Project! with { Layers = [.. document.Project.Layers, Named("fresh", LayerRole.Custom)] };

        await ProjectFile.SaveAsync(projectPath, document with { Project = project, LayerPaths = [.. document.LayerPaths, null] }, Token);

        Assert.True(File.Exists(PathOf("fresh.opj")));
        var reloaded = await ProjectFile.LoadDocumentAsync(projectPath, Token);
        Assert.Equal(["layers/base.opj", "custom.opj", "fresh.opj"], reloaded.LayerPaths);
        Assert.Equal(["base", "custom", "fresh"], reloaded.Project!.Layers.Select(static l => l.Name));
    }

    [Fact]
    public async Task A_convention_name_never_collides_with_a_path_an_existing_layer_already_uses()
    {
        var projectPath = await WriteProjectWithTwoLayers();
        var document = await ProjectFile.LoadDocumentAsync(projectPath, Token);
        var project = document.Project! with { Layers = [.. document.Project.Layers, Named("custom", LayerRole.Custom) with { Manifests = [] }] };

        await ProjectFile.SaveAsync(projectPath, document with { Project = project, LayerPaths = [.. document.LayerPaths, null] }, Token);

        var reloaded = await ProjectFile.LoadDocumentAsync(projectPath, Token);
        Assert.Equal(["layers/base.opj", "custom.opj", "custom-2.opj"], reloaded.LayerPaths);
        Assert.Equal(OpjSamples.Layer().Manifests, reloaded.Project!.Layers[1].Manifests);
    }

    [Fact]
    public async Task Saving_a_document_to_another_directory_rebases_layer_and_unresolved_paths()
    {
        await SaveLayer(System.IO.Path.Combine("a", "layers", "base.opj"), Named("base", LayerRole.Base, readOnly: true));
        await SaveLayer(System.IO.Path.Combine("a", "layers", "custom.opj"), Named("custom", LayerRole.Custom));
        var sourcePath = PathOf("a", "p.opproj");
        await File.WriteAllTextAsync(
            sourcePath,
            """
            {
              "schema": 1, "name": "P", "targetDirectory": "",
              "layers": [
                { "path": "layers/base.opj", "role": "Base", "readOnly": true },
                { "path": "missing/x.opj", "role": "Custom" },
                { "path": "layers\\custom.opj", "role": "Custom", "readOnly": false }
              ]
            }
            """,
            Token);
        var document = await ProjectFile.LoadDocumentAsync(sourcePath, Token);
        Assert.Equal(sourcePath, document.SourcePath);
        var baseBefore = await File.ReadAllBytesAsync(PathOf("a", "layers", "base.opj"), Token);

        var targetPath = PathOf("b", "p.opproj");
        await ProjectFile.SaveAsync(targetPath, document, Token);

        var reloaded = await ProjectFile.LoadDocumentAsync(targetPath, Token);
        Assert.Equal(["base", "custom"], reloaded.Project!.Layers.Select(static l => l.Name));
        Assert.Equal(document.Project!.Layers[0], reloaded.Project.Layers[0]);
        Assert.All(reloaded.LayerPaths, static p => Assert.StartsWith("../a/layers/", p, StringComparison.Ordinal));
        var entry = Assert.Single(reloaded.UnresolvedEntries);
        Assert.Equal(1, entry.Index);
        Assert.Equal(
            System.IO.Path.GetFullPath(PathOf("a", "missing", "x.opj")),
            System.IO.Path.GetFullPath(System.IO.Path.Combine(PathOf("b"), entry.Path)));
        Assert.Equal(DiagnosticCodes.FileNotFound, Assert.Single(reloaded.Diagnostics, static d => d.Code != DiagnosticCodes.LayerPathOutsideProject).Code);
        Assert.Equal(3, reloaded.Diagnostics.Count(static d => d.Code == DiagnosticCodes.LayerPathOutsideProject));
        Assert.Equal(baseBefore, await File.ReadAllBytesAsync(PathOf("a", "layers", "base.opj"), Token));
        Assert.Equal(["p.opproj"], Directory.GetFiles(PathOf("b")).Select(static f => System.IO.Path.GetFileName(f)));
    }

    [Fact]
    public async Task A_layer_entry_that_is_not_an_opj_file_is_never_read_or_written()
    {
        Directory.CreateDirectory(PathOf("proj"));
        var settings = PathOf("x.json");
        await File.WriteAllTextAsync(settings, "{}", Token);
        var projectPath = PathOf("proj", "p.opproj");
        await File.WriteAllTextAsync(
            projectPath,
            """{ "schema": 1, "name": "P", "targetDirectory": "", "layers": [ { "path": "../x.json", "role": "Custom" } ] }""",
            Token);

        var document = await ProjectFile.LoadDocumentAsync(projectPath, Token);

        Assert.Empty(document.Project!.Layers);
        var diagnostic = Assert.Single(document.Diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidProjectFile, diagnostic.Code);
        Assert.Equal(Severity.Error, diagnostic.Severity);
        Assert.Equal("../x.json", Assert.Single(document.UnresolvedEntries).Path);

        await ProjectFile.SaveAsync(projectPath, document, Token);

        Assert.Equal("{}", await File.ReadAllTextAsync(settings, Token));
        Assert.False(File.Exists(settings + ".bak"));
        var reloaded = await ProjectFile.LoadDocumentAsync(projectPath, Token);
        Assert.Equal(new LayerEntry("../x.json", LayerRole.Custom, null, 0), Assert.Single(reloaded.UnresolvedEntries));
    }

    [Theory]
    [InlineData("a\\u0000b.opj")]
    [InlineData("x\\u0000")]
    public async Task An_entry_with_an_invalid_path_is_kept_unresolved_and_written_back(string jsonPath)
    {
        var projectPath = PathOf("p.opproj");
        await File.WriteAllTextAsync(projectPath, $$"""{ "schema": 1, "name": "P", "layers": [ { "path": "{{jsonPath}}" } ] }""", Token);

        var document = await ProjectFile.LoadDocumentAsync(projectPath, Token);

        var entry = Assert.Single(document.UnresolvedEntries);
        Assert.Contains("\0", entry.Path, StringComparison.Ordinal);
        Assert.Contains(document.Diagnostics, static d => d.Severity == Severity.Error);

        await ProjectFile.SaveAsync(projectPath, document, Token);

        var reloaded = await ProjectFile.LoadDocumentAsync(projectPath, Token);
        Assert.Equal(entry, Assert.Single(reloaded.UnresolvedEntries));
    }

    [Fact]
    public async Task Saving_a_document_whose_layer_paths_do_not_match_its_layers_is_refused()
    {
        var projectPath = await WriteProjectWithTwoLayers();
        var document = await ProjectFile.LoadDocumentAsync(projectPath, Token);
        var before = await File.ReadAllBytesAsync(projectPath, Token);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await ProjectFile.SaveAsync(projectPath, document with { LayerPaths = [document.LayerPaths[0]] }, Token));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await ProjectFile.SaveAsync(projectPath, document with { LayerPaths = [.. document.LayerPaths, null] }, Token));

        Assert.Equal(before, await File.ReadAllBytesAsync(projectPath, Token));
        await ProjectFile.SaveAsync(PathOf("q.opproj"), document with { LayerPaths = [] }, Token);
    }

    [Fact]
    public async Task A_v1_opj_opened_as_a_document_has_no_layer_path_so_it_is_saved_by_the_name_convention()
    {
        await File.WriteAllTextAsync(PathOf("Rust.opj"), OpjSamples.V1Fixture, Token);

        var document = await ProjectFile.LoadDocumentAsync(PathOf("Rust.opj"), Token);

        Assert.Equal([null], document.LayerPaths);
        Assert.Empty(document.UnresolvedEntries);
    }

    [Fact]
    public async Task A_v1_file_with_an_unusable_target_directory_does_not_throw()
    {
        var path = PathOf("Weird.opj");
        await File.WriteAllTextAsync(path, """{ "Name": "W", "TargetDirectory": "x\u0000", "Manifests": [] }""", Token);

        var (project, diagnostics) = await ProjectFile.LoadAsync(path, Token);

        Assert.NotNull(project);
        Assert.Contains(diagnostics, static d => d.Severity == Severity.Error && d.Code == DiagnosticCodes.InvalidProjectFile);
    }

    [Fact]
    public async Task Layer_names_that_are_not_file_names_or_collide_get_distinct_safe_file_names()
    {
        var project = new Project("P", string.Empty, null, [Named("a/b:c"), Named("a_b_c"), Named("CON ")]);
        var projectPath = PathOf("P.opproj");

        await ProjectFile.SaveAsync(projectPath, project, Token);
        var (loaded, diagnostics) = await ProjectFile.LoadAsync(projectPath, Token);

        Assert.Empty(diagnostics);
        Assert.Equal(project.Layers.Select(static l => l.Name), loaded!.Layers.Select(static l => l.Name));
        var files = Directory.GetFiles(_temp.Path, "*.opj").Select(static f => System.IO.Path.GetFileName(f)).Distinct().ToArray();
        Assert.Equal(3, files.Length);
        Assert.All(files, static f => Assert.DoesNotContain(':', f));
    }

    [Fact]
    public async Task A_v1_opj_opened_directly_is_a_one_layer_project_and_saves_as_a_v2_layer_plus_a_project_file()
    {
        var v1Path = PathOf("Rust.opj");
        var v1 = Encoding.UTF8.GetBytes(OpjSamples.V1Fixture);
        await File.WriteAllBytesAsync(v1Path, v1, Token);

        var (project, diagnostics) = await ProjectFile.LoadAsync(v1Path, Token);

        Assert.NotNull(project);
        Assert.Equal("Rust", project.Name);
        Assert.Equal("D:\\Servers\\Rust\\Managed", project.TargetDirectory);
        var layer = Assert.Single(project.Layers);
        Assert.Equal("Rust", layer.Name);
        Assert.Equal(4, layer.Manifests.Single().Hooks.Length);
        Assert.Equal(DiagnosticCodes.TargetDirectoryMissing, Assert.Single(diagnostics).Code);

        var projectPath = PathOf("Rust.opproj");
        await ProjectFile.SaveAsync(projectPath, project, Token);

        Assert.Equal(2, OpjSchema.Detect(await File.ReadAllBytesAsync(v1Path, Token)));
        Assert.Equal(v1, await File.ReadAllBytesAsync(v1Path + ".bak", Token));
        var (reloaded, _) = await ProjectFile.LoadAsync(projectPath, Token);
        Assert.Equal(project.Name, reloaded!.Name);
        Assert.Equal(project.TargetDirectory, reloaded.TargetDirectory);
        Assert.Equal(
            layer.Manifests.Single().Hooks.OrderBy(static h => h.Id.Value, StringComparer.Ordinal),
            reloaded.Layers.Single().Manifests.Single().Hooks.OrderBy(static h => h.Id.Value, StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_v2_layer_file_opened_directly_is_a_one_layer_project()
    {
        await SaveLayer("main.opj", Named("main"));

        var (project, diagnostics) = await ProjectFile.LoadAsync(PathOf("main.opj"), Token);

        Assert.Empty(diagnostics);
        Assert.Equal("main", project!.Name);
        Assert.Equal(string.Empty, project.TargetDirectory);
        Assert.Equal(Named("main"), Assert.Single(project.Layers));
    }
}
