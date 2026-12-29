using Oxide.Patcher.Assemblies;

namespace Oxide.Patcher.Decompile;

/// <summary>
/// Which file of a game folder an assembly name stands for.
/// </summary>
internal static class AssemblyFiles
{
    private const string _originalSuffix = "_Original";

    /// <summary>
    /// The file a hook's assembly name stands for: <c>X_Original.dll</c> (the pristine copy the patcher keeps) when it exists, otherwise <c>X.dll</c>.
    /// Follows the rule of <c>AssemblyLoader.Load</c> in Core, except that an already patched file is accepted.
    /// </summary>
    /// <returns>The file to read, or null when neither exists.</returns>
    public static string? FileFor(IAssemblySource source, string assemblyName)
    {
        var original = IsOriginalName(assemblyName) ? assemblyName : OriginalNameOf(assemblyName);
        if (source.Exists(original))
        {
            return original;
        }

        return source.Exists(assemblyName) ? assemblyName : null;
    }

    /// <summary>
    /// The assembly name a hook stores for a file: <c>X.dll</c> for <c>X_Original.dll</c>, any other name unchanged.
    /// </summary>
    public static string HookNameOf(string fileName)
    {
        if (!IsOriginalName(fileName))
        {
            return fileName;
        }

        var extension = Path.GetExtension(fileName);

        return fileName[..^(extension.Length + _originalSuffix.Length)] + extension;
    }

    private static string OriginalNameOf(string fileName)
    {
        var extension = Path.GetExtension(fileName);

        return fileName[..^extension.Length] + _originalSuffix + extension;
    }

    private static bool IsOriginalName(string fileName)
    {
        var extension = Path.GetExtension(fileName);

        return fileName[..^extension.Length].EndsWith(_originalSuffix, StringComparison.OrdinalIgnoreCase);
    }
}
