using Mono.Cecil;

namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Reads assembly images with the reader settings every assembly of the engine uses.
/// </summary>
internal static class AssemblyReading
{
    /// <summary>
    /// Reads a whole stream into memory so that no file stays open.
    /// </summary>
    public static byte[] ReadAll(Stream stream)
    {
        if (stream.CanSeek)
        {
            var remaining = stream.Length - stream.Position;
            if (remaining > Array.MaxLength)
            {
                throw new IOException("The file is too large to be read into memory.");
            }

            var bytes = new byte[remaining];
            stream.ReadExactly(bytes);

            return bytes;
        }

        using var copy = new MemoryStream();
        stream.CopyTo(copy);

        return copy.ToArray();
    }

    /// <summary>
    /// Parses an assembly image held in memory. Resolution of its references goes through <paramref name="resolver"/> and types imported
    /// into it keep pointing at the facade assemblies it already references. <paramref name="metadata"/> replaces the way Cecil finds the
    /// definition of a referenced type.
    /// </summary>
    /// <returns>The assembly, or null with a message when the bytes are not a readable assembly.</returns>
    public static AssemblyDefinition? TryRead(byte[] image, IAssemblyResolver resolver, out string? error, IMetadataResolver? metadata = null)
    {
        var parameters = new ReaderParameters
        {
            AssemblyResolver = resolver,
            MetadataImporterProvider = new FacadeImporterProvider(),
            MetadataResolver = metadata
        };

        try
        {
            error = null;

            return AssemblyDefinition.ReadAssembly(new MemoryStream(image, writable: false), parameters);
        }
#pragma warning disable CA1031 // Cecil surfaces many exception types for a damaged image; any of them means "not a readable assembly".
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            error = ex.Message;

            return null;
        }
    }
}
