namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// What one slot of an argument string names.
/// </summary>
public enum ArgumentKind
{
    /// <summary>
    /// An empty slot or <c>null</c>: a null argument.
    /// </summary>
    Null,

    /// <summary>
    /// <c>this</c> (null in a static method).
    /// </summary>
    This,

    /// <summary>
    /// <c>true</c>.
    /// </summary>
    True,

    /// <summary>
    /// <c>false</c>.
    /// </summary>
    False,

    /// <summary>
    /// <c>pN</c> or <c>aN</c>: a parameter by index.
    /// </summary>
    Parameter,

    /// <summary>
    /// <c>lN</c> or <c>vN</c>: a local variable by index.
    /// </summary>
    Local,

    /// <summary>
    /// <c>rN</c>: the result of the call at listing position N (counted from 1).
    /// </summary>
    Result
}
