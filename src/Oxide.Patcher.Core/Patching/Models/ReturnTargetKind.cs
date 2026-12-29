namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// Where the result of the hook call goes.
/// </summary>
public enum ReturnTargetKind
{
    /// <summary>
    /// <c>lN</c>: a local variable.
    /// </summary>
    Local,

    /// <summary>
    /// <c>aN</c>: a parameter.
    /// </summary>
    Parameter,

    /// <summary>
    /// <c>ret</c> or <c>return</c>: the method's return value.
    /// </summary>
    Return
}
