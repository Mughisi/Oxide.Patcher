using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Legacy;
using Oxide.Patcher.Serialization.V2;
using Oxide.Patcher.Serialization.V2.Dto;

namespace Oxide.Patcher.Serialization.Projects;

/// <summary>
/// The <c>*.opproj</c> project file: a small JSON file (<c>schema: 1</c>) that says which layer files make up a project and
/// where the game assemblies are. Layer paths and a relative target directory are relative to the project file.
/// <code>
/// { "schema": 1, "name": "Rust", "targetDirectory": "Managed", "oxideCore": "Oxide.Core.dll",
///   "layers": [ { "path": "base.opj", "readOnly": true } ] }
/// </code>
/// The order of <c>layers</c> is the order the layers apply in. Older files give an entry a <c>"role"</c>: it is ignored, and kept only on an entry that could not be loaded.
/// <c>"verifyWhenPatching": false</c> turns <see cref="Project.VerifyWhenPatching"/> off; it is not written while it is on. A value that is not true or false is reported and left on.
/// A <c>.opj</c> file (v1 or v2) passed to <see cref="LoadAsync(string, CancellationToken)"/> is opened as a project with that one layer.
/// </summary>
public static partial class ProjectFile
{
    /// <summary>
    /// The extension of project files.
    /// </summary>
    public const string Extension = ".opproj";

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// Loads a project; see <see cref="LoadDocumentAsync(string, CancellationToken)"/>, which also tells where each layer came from. Nothing here throws for bad
    /// input or a missing file: problems come back as diagnostics, and a project whose layers cannot all be loaded still returns the
    /// layers that could. The project is null only when the file itself is missing, unreadable or not a project. A target directory that
    /// does not exist is a warning (<c>OXP1011</c>), never an error: it is kept as written (a Windows path like <c>Z:\NoSuch\Managed</c>
    /// stays verbatim on every OS), except that a relative one is resolved against the project file's directory.
    /// </summary>
    /// <param name="path">A <c>.opproj</c> file, or a <c>.opj</c> layer file to open on its own.</param>
    /// <param name="ct">Cancels the load.</param>
    /// <returns>The project and the diagnostics of the project file and of every layer file.</returns>
    public static ValueTask<(Project? Project, ImmutableArray<Diagnostic> Diagnostics)> LoadAsync(string path, CancellationToken ct) =>
        LoadAsync(path, new ProjectLoadOptions(), ct);

    /// <summary>
    /// Loads a project with explicit options; see <see cref="LoadAsync(string, CancellationToken)"/>.
    /// </summary>
    /// <param name="path">A <c>.opproj</c> file, or a <c>.opj</c> layer file to open on its own.</param>
    /// <param name="options">Which layer paths may be loaded.</param>
    /// <param name="ct">Cancels the load.</param>
    /// <returns>The project and the diagnostics of the project file and of every layer file.</returns>
    public static async ValueTask<(Project? Project, ImmutableArray<Diagnostic> Diagnostics)> LoadAsync(string path, ProjectLoadOptions options, CancellationToken ct)
    {
        var document = await LoadDocumentAsync(path, options, ct).ConfigureAwait(false);

        return (document.Project, document.Diagnostics);
    }

    /// <summary>
    /// Loads a project together with the path each layer was read from and the layer entries that could not be loaded, so that
    /// <see cref="SaveAsync(string, ProjectDocument, ProjectLoadOptions, CancellationToken)"/> can write everything back where it came from. The rules
    /// of <see cref="LoadAsync(string, CancellationToken)"/> apply; a <c>.opj</c> opened on its own has a null layer path. A layer path that is a
    /// network or device path is kept unresolved (<c>OXP1017</c> Warning, see <see cref="ProjectLoadOptions.AllowNetworkLayerPaths"/>); one that
    /// resolves outside the project folder is loaded with an <c>OXP1016</c> Warning, so a front end can ask the user to trust it.
    /// </summary>
    /// <param name="path">A <c>.opproj</c> file, or a <c>.opj</c> layer file to open on its own.</param>
    /// <param name="ct">Cancels the load.</param>
    /// <returns>The document; its project is null when the file itself was unusable.</returns>
    public static ValueTask<ProjectDocument> LoadDocumentAsync(string path, CancellationToken ct) =>
        LoadDocumentAsync(path, new ProjectLoadOptions(), ct);

    /// <summary>
    /// Loads a project document with explicit options; see <see cref="LoadDocumentAsync(string, CancellationToken)"/>.
    /// </summary>
    /// <param name="path">A <c>.opproj</c> file, or a <c>.opj</c> layer file to open on its own.</param>
    /// <param name="options">Which layer paths may be loaded.</param>
    /// <param name="ct">Cancels the load.</param>
    /// <returns>The document; its project is null when the file itself was unusable.</returns>
    public static async ValueTask<ProjectDocument> LoadDocumentAsync(string path, ProjectLoadOptions options, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);

        var diagnostics = new List<Diagnostic>();
        var source = Path.GetFullPath(path);
        try
        {
            var (bytes, problem) = await AtomicFile.ReadAsync(path, ct).ConfigureAwait(false);
            if (bytes is null)
            {
                diagnostics.Add(problem!);

                return new ProjectDocument(null, [], [], Sourced(diagnostics, source));
            }

            var parsed = string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase)
                ? await ReadProjectAsync(bytes, path, options, diagnostics, ct).ConfigureAwait(false)
                : ReadLayerFileAsProject(bytes, path, diagnostics);

            var project = parsed.Project;
            if (project is not null && project.TargetDirectory.Length > 0)
            {
                if (!options.AllowNetworkLayerPaths && IsNetworkOrDevicePath(project.TargetDirectory))
                {
                    // Not even an existence probe: opening a UNC path on Windows sends the user's credentials to that host, and a project
                    // file can come from anyone. The target directory is kept as written.
                    diagnostics.Add(new Diagnostic(
                        DiagnosticCodes.NetworkLayerPathRefused,
                        Severity.Warning,
                        $"The target directory '{project.TargetDirectory}' is a network or device path; it was not checked (ProjectLoadOptions.AllowNetworkLayerPaths allows it)."));
                }
                else if (!Directory.Exists(project.TargetDirectory))
                {
                    diagnostics.Add(new Diagnostic(
                        DiagnosticCodes.TargetDirectoryMissing,
                        Severity.Warning,
                        $"The target directory '{project.TargetDirectory}' does not exist on this machine."));
                }
            }

            return new ProjectDocument(project, parsed.LayerPaths, parsed.Unresolved, Sourced(diagnostics, source), source)
            {
                SkippedEntries = Sourced(parsed.Skipped, source)
            };
        }
#pragma warning disable CA1031 // The loader boundary: no input may crash the caller; the failure is returned as a diagnostic.
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            diagnostics.Add(new Diagnostic(
                DiagnosticCodes.InvalidProjectFile,
                Severity.Error,
                $"Unexpected failure while loading '{path}': {ex.Message}"));

            return new ProjectDocument(null, [], [], Sourced(diagnostics, source));
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// Saves an in-memory project, which has no file origin: every layer goes to <c>&lt;layer name&gt;.opj</c> next to the project file
    /// (the name made safe and unique), see <see cref="SaveAsync(string, ProjectDocument, ProjectLoadOptions, CancellationToken)"/> for the rest, including that a file already
    /// on disk under such a name that the project does not use is overwritten.
    /// </summary>
    /// <param name="path">The <c>.opproj</c> file to write.</param>
    /// <param name="project">The project to save.</param>
    /// <param name="ct">Cancels the save.</param>
    /// <returns>A task that completes when the files are written.</returns>
    public static ValueTask SaveAsync(string path, Project project, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);

        return SaveAsync(path, new ProjectDocument(project, [], [], []), ct);
    }

    /// <summary>
    /// Saves a project document. A layer that has a path is written to that path (relative to the project file) unless it is read-only,
    /// in which case it is never written; a layer without a path is written to <c>&lt;layer name&gt;.opj</c> next to the project file
    /// (the name made safe and distinct from every path in use, see below). Unresolved entries are written back to the project file unchanged,
    /// in their original position. A target directory below the project file's directory is written relative to it, any other
    /// value verbatim. Not atomic across files: layer files are written first and the project file last, each file atomically with
    /// its own <c>.bak</c>, so a failure part-way can leave some layers saved and the project file as it was. A file whose content would not
    /// change is not written at all.
    /// <para>
    /// Saving to a different directory than the one the document was loaded from (<see cref="ProjectDocument.SourcePath"/>) keeps every
    /// reference pointing at the same files: each relative layer path and unresolved entry is rebased (resolved against the source directory,
    /// then written relative to the new directory with <c>/</c> separators; absolute paths stay as they are). The layer files are NOT copied:
    /// an editable layer is written at its rebased location (which is where the new project file now points, so that is usually the original
    /// file), a read-only layer is not written, the rebased path simply points back at the original file.
    /// </para>
    /// <para>
    /// Layers without a path get <c>&lt;layer name&gt;.opj</c>, which avoids the names the project already uses but not other files that
    /// happen to exist in that directory: such a file is overwritten (its previous content kept in <c>.bak</c>).
    /// </para>
    /// </summary>
    /// <param name="path">The <c>.opproj</c> file to write.</param>
    /// <param name="document">
    /// The document to save; its project must not be null and its <see cref="ProjectDocument.LayerPaths"/> must be empty (no layer has a path) or
    /// have one entry per layer, otherwise an <see cref="ArgumentException"/> is thrown before anything is written.
    /// </param>
    /// <param name="ct">Cancels the save.</param>
    /// <returns>A task that completes when the files are written.</returns>
    public static ValueTask SaveAsync(string path, ProjectDocument document, CancellationToken ct) =>
        SaveAsync(path, document, new ProjectLoadOptions(), ct);

    /// <summary>
    /// Saves a project document with explicit options; see <see cref="SaveAsync(string, ProjectDocument, CancellationToken)"/>. Before anything
    /// is written an <see cref="ArgumentException"/> is thrown when a layer path does not end in <c>.opj</c> (only <c>.opj</c> files are layers,
    /// so nothing else is ever overwritten) or when an editable layer would be written to a network or device path and
    /// <see cref="ProjectLoadOptions.AllowNetworkLayerPaths"/> is not set.
    /// </summary>
    /// <param name="path">The <c>.opproj</c> file to write.</param>
    /// <param name="document">The document to save.</param>
    /// <param name="options">Which layer paths may be written.</param>
    /// <param name="ct">Cancels the save.</param>
    /// <returns>A task that completes when the files are written.</returns>
    public static async ValueTask SaveAsync(string path, ProjectDocument document, ProjectLoadOptions options, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(options);

        var project = document.Project ?? throw new ArgumentException("The document has no project to save.", nameof(document));

        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var layers = project.Layers.IsDefault ? [] : project.Layers;
        var paths = document.LayerPaths.IsDefault ? [] : document.LayerPaths;
        var unresolved = document.UnresolvedEntries.IsDefault ? [] : document.UnresolvedEntries;
        if (paths.Length != 0 && paths.Length != layers.Length)
        {
            throw new ArgumentException(
                $"The document has {layers.Length.ToString(CultureInfo.InvariantCulture)} layers but {paths.Length.ToString(CultureInfo.InvariantCulture)} layer paths; they must match one to one.",
                nameof(document));
        }

        for (var i = 0; i < paths.Length; i++)
        {
            if (paths[i] is not { } layerPath)
            {
                continue;
            }

            if (!layerPath.EndsWith(".opj", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"The layer path '{layerPath}' does not end in .opj; only .opj files are written as layers.", nameof(document));
            }

            if (!layers[i].ReadOnly && !options.AllowNetworkLayerPaths && IsNetworkOrDevicePath(layerPath))
            {
                throw new ArgumentException(
                    $"The layer path '{layerPath}' is a network or device path; it is not written unless ProjectLoadOptions.AllowNetworkLayerPaths is set.",
                    nameof(document));
            }
        }

        var sourceDirectory = document.SourcePath is null ? null : Path.GetDirectoryName(Path.GetFullPath(document.SourcePath));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rebase = sourceDirectory is not null && !string.Equals(sourceDirectory, directory, comparison);
        string Rebased(string entryPath) => rebase ? Rebase(sourceDirectory!, directory, entryPath) : entryPath;

        // Every path already in use is reserved first, so a new layer's convention name cannot take one of them.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < paths.Length; i++)
        {
            if (paths[i] is { } layerPath)
            {
                used.Add(Path.GetFullPath(Path.Combine(directory, NormaliseSeparators(Rebased(layerPath)))));
            }
        }

        var rebasedUnresolved = ImmutableArray.CreateBuilder<LayerEntry>(unresolved.Length);
        foreach (var entry in unresolved)
        {
            var rebasedEntry = entry with { Path = Rebased(entry.Path) };
            rebasedUnresolved.Add(rebasedEntry);
            if (TryFullPath(directory, rebasedEntry.Path, out var full))
            {
                used.Add(full);
            }
        }

        var layerDtos = new List<ProjectLayerDto>();
        for (var i = 0; i < layers.Length; i++)
        {
            var layer = layers[i];
            string entryPath;
            if (paths.Length != 0 && paths[i] is { } existing)
            {
                entryPath = Rebased(existing);
                if (!layer.ReadOnly)
                {
                    await new OpjLayerStore(Path.GetFullPath(Path.Combine(directory, NormaliseSeparators(entryPath)))).SaveAsync(layer, ct).ConfigureAwait(false);
                }
            }
            else
            {
                entryPath = UniqueFileName(layer.Name, directory, used);
                await new OpjLayerStore(Path.Combine(directory, entryPath)).SaveAsync(layer, ct).ConfigureAwait(false);
            }

            layerDtos.Add(new ProjectLayerDto { Path = entryPath, ReadOnly = layer.ReadOnly });
        }

        var file = new ProjectFileDto
        {
            Schema = OpjSchema.CurrentProjectSchema,
            Name = project.Name,
            TargetDirectory = ToStoredTargetDirectory(directory, project.TargetDirectory),
            OxideCore = project.OxideCorePath,
            VerifyWhenPatching = project.VerifyWhenPatching ? null : false,
            Layers = MergeInOriginalOrder(layerDtos, rebasedUnresolved.ToImmutable())
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(file, OpjJsonContext.Deterministic.ProjectFileDto);
        byte[] content = [.. json, (byte)'\n'];
        await AtomicFile.WriteAsync(path, content, null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Exports a merged project as one legacy <c>.opj</c> (v1) file, the shape the old Oxide tooling reads, see <see cref="OpjV1Writer"/> for
    /// what is written and what v1 cannot say. The write is atomic and keeps the previous content of an existing file as <c>path + ".bak"</c>
    /// (see the project file save); nothing is written when the file already holds exactly this content. This never touches any other file, but it does not
    /// check where it writes either: a project's own layer files are not protected from it, so when <paramref name="path"/> names one it is replaced. Keeping the export away from them is the
    /// caller's job (the editing session of the application refuses such a path).
    /// </summary>
    /// <param name="path">The <c>.opj</c> file to write; its folder is created when missing.</param>
    /// <param name="project">The merged project to export.</param>
    /// <param name="ct">Cancels the export before the file is replaced.</param>
    /// <returns>A warning for every hook that v1 cannot express and that was left out of the file (<see cref="DiagnosticCodes.LegacyExportHookSkipped"/>), and an information for every clone written without its link (<see cref="DiagnosticCodes.LegacyExportCloneUnlinked"/>); empty when everything was written as it is.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="path"/> is empty, does not end in <c>.opj</c> (only <c>.opj</c> files are written, so a project file is never overwritten),
    /// or is a network or device path (never written, as for layers; nothing is created).
    /// </exception>
    public static async ValueTask<ImmutableArray<Diagnostic>> ExportLegacyAsync(string path, ResolvedProject project, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(project);

        if (!path.EndsWith(".opj", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"The export path '{path}' does not end in .opj; only .opj files are written.", nameof(path));
        }

        if (IsNetworkOrDevicePath(path))
        {
            throw new ArgumentException($"The export path '{path}' is a network or device path; it is not written.", nameof(path));
        }

        var result = OpjV1Writer.WriteWithDiagnostics(project);
        await AtomicFile.WriteAsync(path, result.Content, null, ct).ConfigureAwait(false);

        return result.Diagnostics;
    }

    /// <summary>
    /// A path written relative to <paramref name="sourceDirectory"/>, written relative to <paramref name="newDirectory"/> instead; rooted or unusable paths stay as they are.
    /// </summary>
    private static string Rebase(string sourceDirectory, string newDirectory, string entryPath)
    {
        if (Path.IsPathRooted(entryPath) || WindowsRooted().IsMatch(entryPath) || !TryFullPath(sourceDirectory, entryPath, out var absolute))
        {
            return entryPath;
        }

        return Path.GetRelativePath(newDirectory, absolute).Replace('\\', '/');
    }

    /// <summary>
    /// Puts each unresolved entry back at its original index when that slot exists; layers fill the other slots in order.
    /// </summary>
    private static List<ProjectLayerDto> MergeInOriginalOrder(List<ProjectLayerDto> layers, ImmutableArray<LayerEntry> unresolved)
    {
        var slots = new ProjectLayerDto?[layers.Count + unresolved.Length];
        var leftovers = new List<ProjectLayerDto>();
        foreach (var entry in unresolved)
        {
            var dto = new ProjectLayerDto { Path = entry.Path, Role = entry.Role?.ToString(), ReadOnly = entry.ReadOnly };
            if (entry.Index >= 0 && entry.Index < slots.Length && slots[entry.Index] is null)
            {
                slots[entry.Index] = dto;
            }
            else
            {
                leftovers.Add(dto);
            }
        }

        var next = 0;
        foreach (var dto in layers.Concat(leftovers))
        {
            while (slots[next] is not null)
            {
                next++;
            }

            slots[next] = dto;
        }

        return [.. slots.Select(static d => d!)];
    }

    private static bool TryFullPath(string directory, string path, out string full)
    {
        try
        {
            full = Path.GetFullPath(Path.Combine(directory, NormaliseSeparators(path)));

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            full = string.Empty;

            return false;
        }
    }

    private sealed record Parsed(Project? Project, ImmutableArray<string?> LayerPaths, ImmutableArray<LayerEntry> Unresolved)
    {
        public List<Diagnostic> Skipped { get; init; } = [];
    }

    private static Parsed ReadLayerFileAsProject(byte[] bytes, string path, List<Diagnostic> diagnostics)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (OpjSchema.Detect(bytes) is null)
        {
            var (project, legacyDiagnostics) = LegacyOpjReader.Read(bytes, layerName: Path.GetFileNameWithoutExtension(path));
            diagnostics.AddRange(legacyDiagnostics);
            if (project is null)
            {
                return new Parsed(null, [], []);
            }

            if (!TryResolveTargetDirectory(directory, project.TargetDirectory, out var target))
            {
                diagnostics.Add(new Diagnostic(
                    DiagnosticCodes.InvalidProjectFile,
                    Severity.Error,
                    $"The target directory '{project.TargetDirectory}' is not a valid path; it is kept as written."));
                target = project.TargetDirectory;
            }

            return new Parsed(project with { TargetDirectory = target }, [null], []);
        }

        var (layer, layerDiagnostics) = OpjV2Reader.Read(bytes);
        diagnostics.AddRange(layerDiagnostics);

        return layer is null ? new Parsed(null, [], []) : new Parsed(new Project(layer.Name, string.Empty, null, [layer]), [null], []);
    }

    private static async ValueTask<Parsed> ReadProjectAsync(byte[] bytes, string path, ProjectLoadOptions options, List<Diagnostic> diagnostics, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var span = bytes.AsSpan();
        if (span.StartsWith(Utf8Bom))
        {
            span = span[Utf8Bom.Length..];
        }

        var lines = new LegacyLineMap(span);
        var root = LegacyJsonParser.Parse(span, lines, out var error);
        if (root is null)
        {
            diagnostics.Add(new Diagnostic(
                DiagnosticCodes.MalformedJson,
                Severity.Error,
                $"The project file is not valid JSON: {error.Message}",
                Line: error.Line,
                Column: error.Column));

            return new Parsed(null, [], []);
        }

        Diagnostic Invalid(string message, LegacyJsonValue at)
        {
            var (line, column) = lines.Locate(at.Offset);

            return new Diagnostic(DiagnosticCodes.InvalidProjectFile, Severity.Error, message, Line: line, Column: column);
        }

        var importer = new ProjectImporter(lines, diagnostics);
        var found = diagnostics.Count;
        var model = importer.ReadFile(root, Path.GetFileNameWithoutExtension(path));
        if (model is null)
        {
            return new Parsed(null, [], []);
        }

        // Reading the file itself skips what it reports as an error, and keeps none of it.
        var skipped = diagnostics.Skip(found).Where(static d => d.Severity == Severity.Error).ToList();

        var layers = ImmutableArray.CreateBuilder<Layer>();
        var layerPaths = ImmutableArray.CreateBuilder<string?>();
        var unresolved = ImmutableArray.CreateBuilder<LayerEntry>();
        foreach (var (entry, node) in model.Layers)
        {
            // Only .opj files are layers: anything else (a settings file, say) must never be read as an empty layer and later overwritten.
            if (!entry.Path.EndsWith(".opj", StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(Invalid($"The layer path '{entry.Path}' does not end in .opj; the entry is kept but not loaded.", node));
                unresolved.Add(entry);
                continue;
            }

            // Opening \\host\share on Windows authenticates against that host, so a project file from someone else must not do it silently.
            if (!options.AllowNetworkLayerPaths && IsNetworkOrDevicePath(entry.Path))
            {
                var (line, column) = lines.Locate(node.Offset);
                diagnostics.Add(new Diagnostic(
                    DiagnosticCodes.NetworkLayerPathRefused,
                    Severity.Warning,
                    $"The layer path '{entry.Path}' is a network or device path; the entry is kept but not loaded (ProjectLoadOptions.AllowNetworkLayerPaths allows it).",
                    Line: line,
                    Column: column));
                unresolved.Add(entry);
                continue;
            }

            if (!TryFullPath(directory, entry.Path, out var layerPath))
            {
                diagnostics.Add(Invalid($"The layer path '{entry.Path}' is not a valid path; the entry is kept but not loaded.", node));
                unresolved.Add(entry);
                continue;
            }

            if (IsOutside(directory, layerPath))
            {
                var (line, column) = lines.Locate(node.Offset);
                diagnostics.Add(new Diagnostic(
                    DiagnosticCodes.LayerPathOutsideProject,
                    Severity.Warning,
                    $"The layer path leaves the project folder: {entry.Path} ({layerPath}). Only trust it if you trust the project file.",
                    Line: line,
                    Column: column));
            }

            var result = await new OpjLayerStore(layerPath).LoadAsync(ct).ConfigureAwait(false);
            diagnostics.AddRange(result.Diagnostics);
            if (result.Layer is { } layer)
            {
                layers.Add(layer with { Role = entry.Role ?? layer.Role, ReadOnly = entry.ReadOnly ?? layer.ReadOnly });
                layerPaths.Add(entry.Path);
            }
            else
            {
                unresolved.Add(entry);
            }
        }

        var target = model.TargetDirectory;
        if (!TryResolveTargetDirectory(directory, target, out var resolved))
        {
            diagnostics.Add(Invalid($"The target directory '{target}' is not a valid path; it is kept as written.", model.TargetNode ?? root));
            resolved = target;
        }

        var loaded = new Project(model.Name, resolved, model.OxideCore, layers.ToImmutable()) { VerifyWhenPatching = model.VerifyWhenPatching };

        return new Parsed(loaded, layerPaths.ToImmutable(), unresolved.ToImmutable()) { Skipped = skipped };
    }

    private static bool TryResolveTargetDirectory(string projectDirectory, string target, out string resolved)
    {
        try
        {
            resolved = ResolveTargetDirectory(projectDirectory, target);

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            resolved = target;

            return false;
        }
    }

    /// <summary>
    /// Keeps a rooted path (of either OS) as written and resolves a relative one against the project directory.
    /// </summary>
    private static string ResolveTargetDirectory(string projectDirectory, string target)
    {
        if (target.Length == 0 || Path.IsPathRooted(target) || WindowsRooted().IsMatch(target))
        {
            return target;
        }

        return Path.GetFullPath(Path.Combine(projectDirectory, NormaliseSeparators(target)));
    }

    /// <summary>
    /// The inverse of <see cref="ResolveTargetDirectory"/>: a path below the project directory is stored relative, with forward slashes.
    /// </summary>
    private static string ToStoredTargetDirectory(string projectDirectory, string target)
    {
        if (target.Length == 0 || !Path.IsPathRooted(target))
        {
            return target;
        }

        var relative = Path.GetRelativePath(projectDirectory, target);
        var below = !Path.IsPathRooted(relative)
            && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith("../", StringComparison.Ordinal);

        return below ? relative.Replace('\\', '/') : target;
    }

    /// <summary>
    /// The diagnostics, each naming <paramref name="source"/> as its source unless a layer file already set its own path.
    /// </summary>
    private static ImmutableArray<Diagnostic> Sourced(List<Diagnostic> diagnostics, string source) => [.. diagnostics.Select(d => d.WithSource(source))];

    /// <summary>
    /// True for a network path (<c>\\host\share</c>, <c>//host/share</c>) or a Windows device path (<c>\\?\</c>, <c>\\.\</c>, <c>\??\</c>),
    /// whichever separators it uses.
    /// </summary>
    private static bool IsNetworkOrDevicePath(string path)
    {
        var normalised = path.Replace('/', '\\');

        return normalised.StartsWith(@"\\", StringComparison.Ordinal) || normalised.StartsWith(@"\??\", StringComparison.Ordinal);
    }

    /// <summary>
    /// True when the full <paramref name="layerPath"/> is not inside <paramref name="directory"/>.
    /// </summary>
    private static bool IsOutside(string directory, string layerPath)
    {
        var relative = Path.GetRelativePath(directory, layerPath);

        return Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal);
    }

    private static string NormaliseSeparators(string path) =>
        Path.DirectorySeparatorChar == '/' ? path.Replace('\\', '/') : path.Replace('/', Path.DirectorySeparatorChar);

    /// <summary>
    /// <c>name.opj</c> with characters that are not valid in file names (on any OS) replaced by <c>_</c>, made unique against the paths already
    /// <paramref name="used"/> (full paths, which it adds to) by a numeric suffix.
    /// </summary>
    private static string UniqueFileName(string layerName, string directory, HashSet<string> used)
    {
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars()) { ':', '/', '\\', '*', '?', '"', '<', '>', '|' };
        var builder = new StringBuilder(layerName.Length);
        foreach (var c in layerName)
        {
            builder.Append(invalid.Contains(c) || char.IsControl(c) ? '_' : c);
        }

        var stem = builder.ToString().TrimEnd(' ', '.').TrimStart();
        if (stem.Length == 0)
        {
            stem = "layer";
        }

        if (Oxide.Patcher.Assemblies.WindowsFileNames.IsReservedDeviceName(stem))
        {
            stem = "_" + stem;
        }

        var candidate = stem + ".opj";
        for (var suffix = 2; !used.Add(Path.GetFullPath(Path.Combine(directory, candidate))); suffix++)
        {
            candidate = stem + "-" + suffix.ToString(CultureInfo.InvariantCulture) + ".opj";
        }

        return candidate;
    }

    [GeneratedRegex(@"^(?:[A-Za-z]:[\\/]|\\\\)", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsRooted();

    /// <summary>
    /// The values of a project file before its layers are loaded.
    /// </summary>
    private sealed record ProjectModel(string Name, string TargetDirectory, LegacyJsonValue? TargetNode, string? OxideCore, bool VerifyWhenPatching, ImmutableArray<(LayerEntry Entry, LegacyJsonValue Node)> Layers);

    private sealed class ProjectImporter(LegacyLineMap lines, List<Diagnostic> diagnostics) : OpjTreeImporter(lines, diagnostics)
    {
        public ProjectModel? ReadFile(LegacyJsonValue root, string defaultName)
        {
            if (root.Kind != LegacyJsonKind.Object)
            {
                Report(DiagnosticCodes.InvalidProjectFile, Severity.Error, "The project file must contain a JSON object.", root);

                return null;
            }

            var schemaNode = root.Find("schema");
            if (schemaNode is not { Kind: LegacyJsonKind.Number }
                || !int.TryParse(schemaNode.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var schema))
            {
                Report(DiagnosticCodes.InvalidProjectFile, Severity.Error, "The project file needs a 'schema' number.", schemaNode ?? root);

                return null;
            }

            if (schema != OpjSchema.CurrentProjectSchema)
            {
                Report(
                    DiagnosticCodes.UnsupportedSchema,
                    Severity.Error,
                    $"The project file uses schema version {schema.ToString(CultureInfo.InvariantCulture)}; this tool reads version {OpjSchema.CurrentProjectSchema.ToString(CultureInfo.InvariantCulture)}.",
                    schemaNode);

                return null;
            }

            var scope = new ImportScope(DiagnosticCodes.InvalidProjectFile, "project", null);
            var name = OptionalString(scope, root, "name") ?? defaultName;
            var target = OptionalString(scope, root, "targetDirectory") ?? string.Empty;
            var oxideCore = OptionalString(scope, root, "oxideCore");
            if (scope.Failed)
            {
                return null;
            }

            var entries = ImmutableArray.CreateBuilder<(LayerEntry, LegacyJsonValue)>();
            var layersNode = root.Find("layers");
            if (layersNode is { IsNull: false })
            {
                if (layersNode.Kind != LegacyJsonKind.Array)
                {
                    Report(DiagnosticCodes.InvalidProjectFile, Severity.Error, "'layers' must be an array.", layersNode);
                }
                else
                {
                    for (var index = 0; index < layersNode.Items.Count; index++)
                    {
                        var item = layersNode.Items[index];
                        if (ReadEntry(item, index) is { } entry)
                        {
                            entries.Add((entry, item));
                        }
                    }
                }
            }

            return new ProjectModel(name, target, root.Find("targetDirectory"), oxideCore, ReadVerifyWhenPatching(root), entries.ToImmutable());
        }

        // Unlike the other values of the file, a bad one does not stop the load: the setting keeps its default, which checks more, not less.
        private bool ReadVerifyWhenPatching(LegacyJsonValue root)
        {
            var node = root.Find("verifyWhenPatching");
            if (node is null || node.IsNull || node.Kind == LegacyJsonKind.True)
            {
                return true;
            }

            if (node.Kind == LegacyJsonKind.False)
            {
                return false;
            }

            Report(DiagnosticCodes.InvalidProjectFile, Severity.Warning, "'verifyWhenPatching' of project must be true or false; it is left on.", node);

            return true;
        }

        private LayerEntry? ReadEntry(LegacyJsonValue item, int index)
        {
            if (item.Kind != LegacyJsonKind.Object)
            {
                Report(DiagnosticCodes.InvalidProjectFile, Severity.Error, "A layer entry must be a JSON object; it is skipped.", item);

                return null;
            }

            var scope = new ImportScope(DiagnosticCodes.InvalidProjectFile, "layer entry", null);
            var layerPath = RequiredString(scope, item, "path");
            LayerRole? role = item.Find("role") is { IsNull: false } ? OptionalEnum<LayerRole>(scope, item, "role") : null;
            bool? readOnly = item.Find("readOnly") is { IsNull: false } ? OptionalBool(scope, item, "readOnly") : null;

            return scope.Failed || layerPath is null ? null : new LayerEntry(layerPath, role, readOnly, index);
        }
    }
}
