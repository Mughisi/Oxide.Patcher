using Mono.Cecil;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Tells whether an assembly references Oxide.Core, as a patched game file does.
/// </summary>
internal static class OxideCoreReference
{
    private const string _oxideCoreName = "Oxide.Core";

    /// <summary>
    /// Whether the assembly in <paramref name="image"/> references Oxide.Core.
    /// </summary>
    /// <param name="image">The bytes of the file.</param>
    /// <returns>Null when the bytes are not a readable assembly.</returns>
    public static bool? Of(byte[] image)
    {
        try
        {
            using var module = ModuleDefinition.ReadModule(new MemoryStream(image, writable: false));

            return module.AssemblyReferences.Any(static reference => reference.Name == _oxideCoreName);
        }
#pragma warning disable CA1031 // Cecil surfaces many exception types for a damaged image; any of them means "not a readable assembly".
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return null;
        }
    }
}
