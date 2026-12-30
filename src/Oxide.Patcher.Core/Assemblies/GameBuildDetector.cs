using System.Buffers.Binary;
using Mono.Cecil;

namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Tells which build of the game an assembly belongs to, so a layer can record the build it was made for.
/// </summary>
public static class GameBuildDetector
{
    /// <summary>
    /// Reads the assembly version and, when the assembly (or its main module) carries an attribute named <c>BuildId</c> or
    /// <c>BuildIdAttribute</c>, the first constructor argument of that attribute.
    /// </summary>
    /// <param name="assembly">The assembly to inspect.</param>
    /// <returns>
    /// <c>version</c> or <c>version+buildId</c>, for example <c>1.2.3.4+98765</c>; null when the version is <c>0.0.0.0</c> and there is no build id.
    /// </returns>
    public static string? Detect(AssemblyDefinition assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        var version = assembly.Name.Version;
        var buildId = FindBuildId(assembly.CustomAttributes) ?? FindBuildId(assembly.MainModule.CustomAttributes);
        var hasVersion = version is not null && version != new Version(0, 0, 0, 0);
        if (!hasVersion && buildId is null)
        {
            return null;
        }

        var text = version?.ToString() ?? "0.0.0.0";

        return buildId is null ? text : text + "+" + buildId;
    }

    /// <summary>
    /// The <c>TimeDateStamp</c> in the PE header of a file, which tells one build of an assembly from another: compiling changes it, patching keeps it.
    /// </summary>
    /// <param name="image">The bytes of the file.</param>
    /// <returns>The stamp; 0 when there is none to read, which tells nothing.</returns>
    public static uint StampOf(ReadOnlySpan<byte> image)
    {
        if (image.Length < 0x40 || !image.StartsWith("MZ"u8))
        {
            return 0;
        }

        // The PE signature, the machine and the number of sections come before the stamp.
        var header = BinaryPrimitives.ReadInt32LittleEndian(image[0x3C..]);

        return header >= 0 && header <= image.Length - 12 && image[header..].StartsWith("PE\0\0"u8)
            ? BinaryPrimitives.ReadUInt32LittleEndian(image[(header + 8)..])
            : 0;
    }

    private static string? FindBuildId(IEnumerable<CustomAttribute> attributes)
    {
        foreach (var attribute in attributes)
        {
            if (attribute.AttributeType.Name is not ("BuildId" or "BuildIdAttribute") || attribute.ConstructorArguments.Count == 0)
            {
                continue;
            }

            var value = Convert.ToString(attribute.ConstructorArguments[0].Value, System.Globalization.CultureInfo.InvariantCulture)?.Trim();
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        return null;
    }
}
