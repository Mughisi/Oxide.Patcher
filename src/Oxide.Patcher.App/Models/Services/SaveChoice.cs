namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// What the user chose when asked to save a document with unsaved changes.
/// </summary>
public enum SaveChoice
{
    /// <summary>
    /// Save the changes, then continue.
    /// </summary>
    Save,

    /// <summary>
    /// Throw the changes away and continue.
    /// </summary>
    Discard,

    /// <summary>
    /// Do not continue; keep the document open as it is.
    /// </summary>
    Cancel,
}
