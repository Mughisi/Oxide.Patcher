namespace Oxide.Patcher.App.Models.Hooks;

/// <summary>
/// On which side of the statement on its line a Simple hook runs.
/// </summary>
public enum InsertSide
{
    /// <summary>
    /// Right before the statement.
    /// </summary>
    Before,

    /// <summary>
    /// Right after the statement.
    /// </summary>
    After,
}
