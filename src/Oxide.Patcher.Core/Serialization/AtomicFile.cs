using Oxide.Patcher.Diagnostics;

namespace Oxide.Patcher.Serialization;

/// <summary>
/// File access shared by the layer store and the project file.
/// </summary>
internal static class AtomicFile
{
    /// <summary>
    /// Replaces the content of <paramref name="path"/> without leaving a half-written file: a temp file of this write's own replaces the target once
    /// completely written, and the previous content is kept as <c>path + ".bak"</c>. On failure or cancellation the target and backup are untouched.
    /// Missing directories are created, and unchanged content is not rewritten.
    /// </summary>
    /// <param name="path">The file to write.</param>
    /// <param name="content">The new content.</param>
    /// <param name="createTemp">Opens the temp file for writing; null for a normal file stream.</param>
    /// <param name="ct">Cancels the write before the target is replaced.</param>
    public static async ValueTask WriteAsync(string path, ReadOnlyMemory<byte> content, Func<string, Stream>? createTemp, CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            ct.ThrowIfCancellationRequested();

            if (await HasContentAsync(fullPath, content, ct).ConfigureAwait(false))
            {
                return;
            }

            var stream = createTemp is null
                ? new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous)
                : createTemp(temp);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(content, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                if (stream is FileStream file)
                {
                    file.Flush(flushToDisk: true);
                }
            }

            ct.ThrowIfCancellationRequested();

            if (File.Exists(fullPath))
            {
                File.Replace(temp, fullPath, fullPath + ".bak");
            }
            else
            {
                File.Move(temp, fullPath);
            }

            DeleteQuietly(fullPath + ".tmp");
        }
        catch
        {
            DeleteQuietly(temp);
            throw;
        }
    }

    private static async ValueTask<bool> HasContentAsync(string path, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(path);

            return info.Exists && info.Length == content.Length && (await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false)).AsSpan().SequenceEqual(content.Span);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads a whole file; the problems that are expected (missing, unreadable) come back as a diagnostic instead of an exception.
    /// </summary>
    public static async ValueTask<(byte[]? Bytes, Diagnostic? Problem)> ReadAsync(string path, CancellationToken ct)
    {
        try
        {
            return (await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, new Diagnostic(DiagnosticCodes.FileNotFound, Severity.Error, $"The file '{path}' does not exist."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return (null, new Diagnostic(DiagnosticCodes.FileUnreadable, Severity.Error, $"The file '{path}' could not be read: {ex.Message}"));
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The original failure is the one worth reporting.
        }
    }
}
