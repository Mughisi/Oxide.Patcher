namespace Oxide.Patcher.Serialization.Projects;

/// <summary>
/// Options for loading and saving a <c>.opproj</c> project file (<see cref="ProjectFile"/>). A project file can come from anyone (a pull
/// request, a download), so the defaults are the safe ones.
/// </summary>
public sealed record ProjectLoadOptions
{
    /// <summary>
    /// When true, layer paths and a target directory that are network or device paths are loaded, checked and saved like any other. The default, false,
    /// leaves them unloaded or unchecked with an <c>OXP1017</c> Warning (opening a UNC path on Windows sends the user's credentials to that host) and refuses
    /// to save an editable layer to one. Layer paths that only leave the project folder are always loaded, with an <c>OXP1016</c> Warning.
    /// </summary>
    public bool AllowNetworkLayerPaths { get; init; }
}
