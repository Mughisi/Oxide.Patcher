using System.Collections.Immutable;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The output stage of a run: every assembly is serialised before the first file is written, and a failed write is undone.
/// </summary>
internal sealed partial class PatchRun
{
    /// <summary>
    /// Serialises every loaded assembly deterministically (the same input gives the same bytes). When one cannot be serialised nothing is written at all.
    /// </summary>
    /// <returns>The files to write, in manifest order, or null when an assembly could not be serialised.</returns>
    private List<(string Path, byte[] Content)>? Serialize(LoadedAssembly[] assemblies, string outputFolder)
    {
        var outputs = new List<(string Path, byte[] Content)>();
        var failed = false;
        for (var i = 0; i < Manifests.Length; i++)
        {
            _ct.ThrowIfCancellationRequested();

            Progress(PatchEngine.WritingStage, i + 1, Manifests.Length);
            if (assemblies[i].Assembly is not { } assembly)
            {
                continue;
            }

            var name = Manifests[i].AssemblyName;
            if (TrySerialize(assembly, name) is { } content)
            {
                outputs.Add((outputFolder + name, content));
            }
            else
            {
                failed = true;
            }
        }

        return failed ? null : outputs;
    }

    /// <summary>
    /// Serialises one assembly deterministically (R8); reports the problem and returns null when it cannot be.
    /// </summary>
    private byte[]? TrySerialize(AssemblyDefinition assembly, string name)
    {
        try
        {
            using var stream = new MemoryStream();
            assembly.Write(stream, new WriterParameters { DeterministicMvid = true });

            return stream.ToArray();
        }
#pragma warning disable CA1031 // Cecil throws many exception types for a body it cannot encode; any of them means this output cannot be produced.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            _otherProblems++;
            var message = $"'{name}' could not be serialised, so no assembly of this run is written: {ex.GetType().Name}: {ex.Message}";
            Report(DiagnosticCodes.OutputWriteFailed, Severity.Error, message, assembly: name);
            PatchEngineLog.Problem(Logger, message);

            return null;
        }
    }

    /// <summary>
    /// Finds the files a write would replace although they may be a newer game build (<see cref="StaleOriginal"/>), now that the output is known: a current file that
    /// equals this run's output is not one. Each gets a warning; with <see cref="PatchOptions.RefuseStaleOriginals"/> a suspect that is not allowed refuses the write.
    /// </summary>
    private void CheckStaleOriginals(List<(string Path, byte[] Content)>? outputs, string outputFolder)
    {
        var produced = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, content) in outputs ?? [])
        {
            produced[AssemblyPath.Normalize(path[outputFolder.Length..], nameof(outputs))] = content;
        }

        var suspects = _loader.FindStaleOriginals((name, image) => produced.TryGetValue(name, out var content) && image.AsSpan().SequenceEqual(content));

        // Only a file this run would write can be lost: Oxide.Core is read through the same loader and is only warned about.
        _staleOriginals = [.. suspects.Where(s => produced.ContainsKey(s.AssemblyName))];
        var guarded = _options is { RefuseStaleOriginals: true, DryRun: false } && outputs is not null;
        var refused = guarded ? _staleOriginals.Where(s => !_options.AllowedStaleOriginals.Contains(s)).ToList() : [];
        _writeRefused = refused.Count > 0;
        foreach (var suspect in suspects)
        {
            var replaced = guarded && !_writeRefused && _staleOriginals.Contains(suspect);
            var message = replaced
                ? $"'{suspect.AssemblyName}' had no Oxide calls and differed from '{suspect.OriginalName}'; this run was allowed to replace it with a patched copy of '{suspect.OriginalName}'. If it was a newer game build, get the game's own file again (verify the game files) and delete '{suspect.OriginalName}' before the next run."
                : AssemblyLoader.StaleOriginalMessage(suspect.AssemblyName, suspect.OriginalName);
            Report(DiagnosticCodes.OriginalMayBeStale, Severity.Warning, message, assembly: suspect.AssemblyName);
        }

        if (_writeRefused)
        {
            _otherProblems++;
            var names = string.Join(", ", refused.Select(static s => $"'{s.AssemblyName}'"));
            var message = $"Nothing was written: {names} may be a newer game build than the pristine copy this run started from, and the current file would be lost.";
            Report(DiagnosticCodes.StaleOriginalWriteRefused, Severity.Error, message);
            PatchEngineLog.Problem(Logger, message);
        }
    }

    /// <summary>
    /// Writes the new <c>_Original</c> copies, then the patched assemblies; an existing pristine copy is never overwritten. When a patched assembly cannot
    /// be written, those already written are taken back (previous bytes restored, or the new file deleted). Nothing is deleted from an output that cannot
    /// be read back; the files left are named in the error. The new <c>_Original</c> copies stay.
    /// </summary>
    /// <returns>The files that hold new content afterwards.</returns>
    private ImmutableArray<string> Commit(List<(string Path, byte[] Content)> outputs)
    {
        var written = ImmutableArray.CreateBuilder<string>();
        if (_output is IAssemblySource existing && _originals.Pending.FirstOrDefault(p => existing.Exists(p.Path)).Path is { } taken)
        {
            WriteFailed($"The pristine copy '{taken}' appeared after this run had read the folder, and a pristine copy is never overwritten; nothing was written. Run it again.", taken);

            return [];
        }

        foreach (var (path, content) in _originals.Pending)
        {
            if (TryWrite(path, content) is { } error)
            {
                WriteFailed($"The pristine copy '{path}' could not be written ({error}); no patched assembly was written.", path);

                return written.ToImmutable();
            }

            written.Add(path);
        }

        var previous = outputs.Select(o => ReadPrevious(o.Path)).ToArray();
        for (var k = 0; k < outputs.Count; k++)
        {
            var (path, content) = outputs[k];
            if (TryWrite(path, content) is not { } error)
            {
                written.Add(path);
                PatchEngineLog.Written(Logger, path);
                continue;
            }

            var undone = new List<string>();
            var left = new List<string>();
            for (var j = 0; j < k; j++)
            {
                var earlier = outputs[j].Path;
                if (Undo(earlier, previous[j]))
                {
                    undone.Add(earlier);
                    written.Remove(earlier);
                }
                else
                {
                    left.Add(earlier);
                }
            }

            var message = $"'{path}' could not be written ({error}); the assemblies after it were not written."
                + (undone.Count > 0 ? $" Took back {string.Join(", ", undone)} (previous content restored, or the new file deleted)." : string.Empty)
                + (left.Count > 0 ? $" Left {string.Join(", ", left)} with this run's output (its previous state is unknown or it could not be taken back) while the others do not have it." : string.Empty);
            WriteFailed(message, path);

            return written.ToImmutable();
        }

        return written.ToImmutable();
    }

    /// <summary>
    /// Takes back one file written in this run: its previous bytes, or a delete when it did not exist; nothing when its previous state is unknown.
    /// </summary>
    private bool Undo(string path, PreviousContent previous)
    {
        if (previous.Unknown)
        {
            return false;
        }

        if (previous.Bytes is { } bytes)
        {
            return TryWrite(path, bytes) is null;
        }

        try
        {
            _output.Delete(path);

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private void WriteFailed(string message, string path)
    {
        _otherProblems++;
        Report(DiagnosticCodes.OutputWriteFailed, Severity.Error, message, assembly: path);
        PatchEngineLog.Problem(Logger, message);
    }

    /// <summary>
    /// Writes one file (atomic per file by the sink's contract).
    /// </summary>
    /// <returns>Null when written, else the error message.</returns>
    private string? TryWrite(string path, byte[] content)
    {
        try
        {
            _output.Write(path, content);

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// What an output path held before the run: its bytes, nothing (absent), or unknown when the output cannot be read back.
    /// </summary>
    private PreviousContent ReadPrevious(string path)
    {
        if (_output is not IAssemblySource readable)
        {
            return PreviousContent.UnknownState;
        }

        try
        {
            if (!readable.Exists(path))
            {
                return PreviousContent.Absent;
            }

            using var stream = readable.OpenRead(path);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);

            return new PreviousContent(copy.ToArray(), false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return PreviousContent.UnknownState;
        }
    }

    /// <summary>
    /// The content an output path had before the run: <see cref="Bytes"/> when it existed, null bytes when it did not, or <see cref="Unknown"/>.
    /// </summary>
    private readonly record struct PreviousContent(byte[]? Bytes, bool Unknown)
    {
        public static PreviousContent Absent => new(null, false);

        public static PreviousContent UnknownState => new(null, true);
    }

    /// <summary>
    /// Holds the <c>_Original</c> copies the loader makes, so they are written only together with the output.
    /// </summary>
    private sealed class PendingOriginals : IAssemblySink
    {
        public List<(string Path, byte[] Content)> Pending { get; } = [];

        public void Write(string relativePath, ReadOnlyMemory<byte> content) => Pending.Add((relativePath, content.ToArray()));

        public void Delete(string relativePath) => Pending.RemoveAll(p => p.Path == relativePath);
    }
}
