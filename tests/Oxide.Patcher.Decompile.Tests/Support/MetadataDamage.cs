using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// Spoils one chosen item of an assembly image, in place, so that everything else stays readable.
/// </summary>
internal static class MetadataDamage
{
    /// <summary>
    /// Spoils the signatures of the generic interfaces a type implements.
    /// </summary>
    public static void InterfaceSignatures(byte[] image, string type) => Edit(image, (pe, metadata, copy) =>
    {
        var definition = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Single(t => metadata.GetString(t.Name) == type);
        foreach (var handle in definition.GetInterfaceImplementations())
        {
            var specification = (TypeSpecificationHandle)metadata.GetInterfaceImplementation(handle).Interface;
            Spoil(copy, pe, metadata, metadata.GetTypeSpecification(specification).Signature, keep: 0);
        }
    });

    /// <summary>
    /// Spoils the return type in the signature of a method; no other method may have the same signature.
    /// </summary>
    public static void MethodSignature(byte[] image, string method) => Edit(image, (pe, metadata, copy) =>
    {
        var definition = metadata.MethodDefinitions.Select(metadata.GetMethodDefinition).Single(m => metadata.GetString(m.Name) == method);

        // Calling convention and parameter count stay; the return type follows them.
        Spoil(copy, pe, metadata, definition.Signature, keep: 2);
    });

    /// <summary>
    /// Spoils the type of the constant of a field.
    /// </summary>
    public static void Constant(byte[] image, string field) => Edit(image, (pe, metadata, copy) =>
    {
        var definition = metadata.FieldDefinitions.Select(metadata.GetFieldDefinition).Single(f => metadata.GetString(f.Name) == field);
        var row = MetadataTokens.GetRowNumber(definition.GetDefaultValue());
        copy[pe.PEHeaders.MetadataStartOffset + metadata.GetTableMetadataOffset(TableIndex.Constant) + ((row - 1) * metadata.GetTableRowSize(TableIndex.Constant))] = 0xFF;
    });

    private static void Edit(byte[] image, Action<PEReader, MetadataReader, byte[]> edit)
    {
        using var pe = new PEReader(new MemoryStream([.. image], writable: false));
        edit(pe, pe.GetMetadataReader(), image);
    }

    private static void Spoil(byte[] image, PEReader pe, MetadataReader metadata, BlobHandle blob, int keep)
    {
        // Short blobs have a one-byte length in front of their content.
        var length = metadata.GetBlobBytes(blob).Length;
        var start = pe.PEHeaders.MetadataStartOffset + metadata.GetHeapMetadataOffset(HeapIndex.Blob) + MetadataTokens.GetHeapOffset(blob) + 1;
        image.AsSpan(start + keep, length - keep).Fill(0xFF);
    }
}
