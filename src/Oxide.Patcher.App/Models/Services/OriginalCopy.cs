namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// An assembly of the game that has an <c>_Original</c> copy which says something else than the assembly's own file.
/// </summary>
/// <param name="Assembly">The file name of the assembly.</param>
/// <param name="Original">The file name of the copy.</param>
/// <param name="State">How the two relate.</param>
internal sealed record OriginalCopy(string Assembly, string Original, OriginalCopyState State);
