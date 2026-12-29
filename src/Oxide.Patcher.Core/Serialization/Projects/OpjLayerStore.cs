using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Legacy;
using Oxide.Patcher.Serialization.V2;

namespace Oxide.Patcher.Serialization.Projects;

/// <summary>
/// An <see cref="ILayerStore"/> backed by one <c>.opj</c> file. Loads v1 and v2 files and always saves v2, atomically, keeping the previous content as
/// <c>path + ".bak"</c>. <see cref="Oxide.Patcher.Models.Layer.ReadOnly"/> is ignored (the caller enforces it), and a v1 file's project name and
/// target directory are only available through <see cref="ProjectFile"/>.
/// </summary>
public sealed class OpjLayerStore : ILayerStore
{
    private readonly string _path;
    private readonly Func<string, Stream>? _createTemp;

    /// <summary>
    /// Creates a store for the file at <paramref name="path"/>.
    /// </summary>
    /// <param name="path">Path of the <c>.opj</c> file; it need not exist yet.</param>
    public OpjLayerStore(string path)
        : this(path, null)
    {
    }

    internal OpjLayerStore(string path, Func<string, Stream>? createTemp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        _path = path;
        _createTemp = createTemp;
    }

    /// <summary>
    /// The file this store reads and writes.
    /// </summary>
    public string Path => _path;

    /// <inheritdoc />
    public async ValueTask<LayerLoadResult> LoadAsync(CancellationToken ct)
    {
        var (bytes, problem) = await AtomicFile.ReadAsync(_path, ct).ConfigureAwait(false);
        if (bytes is null)
        {
            return new LayerLoadResult(null, problem is null ? [] : [problem.WithSource(_path)]);
        }

        return Parse(bytes, _path);
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync(Layer layer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(layer);

        await AtomicFile.WriteAsync(_path, OpjV2Writer.Write(layer), _createTemp, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the bytes of a v1 or v2 layer file; a v1 layer is named after the file. Every diagnostic gets <paramref name="path"/> as its source.
    /// </summary>
    internal static LayerLoadResult Parse(byte[] bytes, string path)
    {
        if (OpjSchema.Detect(bytes) is not null)
        {
            var (layer, diagnostics) = OpjV2Reader.Read(bytes);

            return new LayerLoadResult(layer, [.. diagnostics.Select(d => d.WithSource(path))]);
        }

        var (project, legacyDiagnostics) = LegacyOpjReader.Read(bytes, layerName: System.IO.Path.GetFileNameWithoutExtension(path));

        return new LayerLoadResult(project?.Layers[0], [.. legacyDiagnostics.Select(d => d.WithSource(path))]) { IsLegacyFormat = project is not null };
    }
}
