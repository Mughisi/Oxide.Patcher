namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// How an assembly of the game relates to the <c>_Original</c> copy beside it. The build of a file is told by the <c>TimeDateStamp</c> of its PE header.
/// </summary>
internal enum OriginalCopyState
{
    /// <summary>
    /// Another file of the copy's build: patched.
    /// </summary>
    SameBuild,

    /// <summary>
    /// A file of another build that does not reference Oxide.Core: a game update, after which the copy is old.
    /// </summary>
    NewBuild,

    /// <summary>
    /// A file of another build that references Oxide.Core, so it is patched: neither it nor the copy holds the current build unpatched.
    /// </summary>
    PatchedOtherBuild,

    /// <summary>
    /// A file that references Oxide.Core, without a build stamp on it or on the copy.
    /// </summary>
    PatchedUnknownBuild,

    /// <summary>
    /// The file is not there.
    /// </summary>
    Missing,

    /// <summary>
    /// The file is in use or not a readable assembly.
    /// </summary>
    Unreadable,
}
