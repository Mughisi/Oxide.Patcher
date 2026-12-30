using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;

namespace Oxide.Patcher.Authoring.References;

/// <summary>
/// The assemblies the C# code of a hook is compiled against. One instance serves any number of compilations.
/// </summary>
public sealed class SnippetReferences
{
    private SnippetReferences(ImmutableArray<MetadataReference> all) => All = all;

    /// <summary>
    /// The references, the target first.
    /// </summary>
    internal ImmutableArray<MetadataReference> All { get; }

    /// <summary>
    /// Makes the set for one game assembly.
    /// </summary>
    /// <param name="publicizedTarget">The copy of the game assembly made by <see cref="AssemblyPublicizer"/>. The set keeps the array, as it does those of <paramref name="others"/>: none may be changed afterwards.</param>
    /// <param name="others">
    /// The assemblies the game assembly and the code refer to. One that is no .NET assembly is skipped, as is one with the name of the target or of
    /// an earlier one.
    /// </param>
    /// <returns>The set.</returns>
    /// <exception cref="BadImageFormatException"><paramref name="publicizedTarget"/> is not a .NET assembly.</exception>
    public static SnippetReferences Create(byte[] publicizedTarget, IEnumerable<byte[]> others)
    {
        ArgumentNullException.ThrowIfNull(publicizedTarget);
        ArgumentNullException.ThrowIfNull(others);

        var target = AssemblyName(publicizedTarget) ?? throw new BadImageFormatException("The target is not a .NET assembly.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { target };
        var references = ImmutableArray.CreateBuilder<MetadataReference>();
        references.Add(MetadataReference.CreateFromImage(ImmutableCollectionsMarshal.AsImmutableArray(publicizedTarget)));
        foreach (var image in others)
        {
            if (AssemblyName(image) is { } name && names.Add(name))
            {
                references.Add(MetadataReference.CreateFromImage(ImmutableCollectionsMarshal.AsImmutableArray(image)));
            }
        }

        return new SnippetReferences(references.ToImmutable());
    }

    /// <summary>
    /// The simple name of an assembly, or null when the bytes are not a .NET assembly.
    /// </summary>
    private static string? AssemblyName(byte[] image)
    {
        try
        {
            using var file = new PEReader(new MemoryStream(image, writable: false));
            if (!file.HasMetadata)
            {
                return null;
            }

            var metadata = file.GetMetadataReader();

            return metadata.IsAssembly ? metadata.GetString(metadata.GetAssemblyDefinition().Name) : null;
        }
#pragma warning disable CA1031 // Damaged headers surface as several exception types; any of them means "not an assembly".
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return null;
        }
    }
}
