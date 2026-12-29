namespace Oxide.Patcher.Assemblies.Models;

/// <summary>
/// An assembly whose pristine copy may be from an older game build: the current <c>X.dll</c> has no Oxide calls, is not the pristine copy and is not what the run
/// produces either. Writing the run replaces that file with a patched copy of the old build, and nothing keeps it.
/// </summary>
/// <param name="AssemblyName">The current file (<c>X.dll</c>), relative to the assembly folder.</param>
/// <param name="OriginalName">The pristine copy the run started from (<c>X_Original.dll</c>).</param>
/// <param name="CurrentHash">The SHA-256 of the current file (upper-case hexadecimal), so that allowing this file does not allow another one that took its place.</param>
public sealed record StaleOriginal(string AssemblyName, string OriginalName, string CurrentHash);
