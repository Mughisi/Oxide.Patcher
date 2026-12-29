namespace Oxide.Patcher.Models;

/// <summary>
/// What an injection index counts against.
/// </summary>
public enum IndexBase
{
    /// <summary>
    /// Legacy meaning: the index counts instructions after earlier hooks changed the body.
    /// </summary>
    Modified,

    /// <summary>
    /// The index counts instructions of the original, unmodified body.
    /// </summary>
    Original
}
