namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// Which state of the method the code pane of a hook shows.
/// </summary>
public enum CodeStage
{
    /// <summary>
    /// The method as the hook goes into it, with the hook drawn into it: the lines and instructions it adds and removes.
    /// </summary>
    Combined,

    /// <summary>
    /// The method as the earlier hooks leave it, without this one and the later ones, with nothing drawn into it. A place can be picked from it.
    /// </summary>
    Before,

    /// <summary>
    /// The method with the earlier hooks and this one, without the later ones. It is only for looking.
    /// </summary>
    After,
}
