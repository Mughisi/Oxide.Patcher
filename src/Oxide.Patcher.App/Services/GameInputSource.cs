using Oxide.Patcher.Assemblies;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Builds the read-only input of the engine runners: the game folder as an <see cref="IAssemblySource"/>, with Oxide.Core taken from another file when the user points there.
/// The patch runner and the docs runner share it, so both read the game the same way. Nothing is ever written through it.
/// </summary>
internal static class GameInputSource
{
    private const string _defaultOxideCore = "Oxide.Core.dll";

    /// <summary>
    /// The game folder, with Oxide.Core answered from <paramref name="oxideCorePath"/> when that is given.
    /// </summary>
    /// <param name="gameFolder">The folder of the game's managed assemblies.</param>
    /// <param name="oxideCorePath">The path of <c>Oxide.Core.dll</c> or of a folder that holds it; null or blank leaves Oxide.Core to the game folder.</param>
    /// <param name="projectOxideCorePath">The path (relative to the game folder) the project names for Oxide.Core: the path the engine asks for, which the overlay answers; null means <c>Oxide.Core.dll</c>.</param>
    /// <returns>The source; the game folder is only read.</returns>
    public static IAssemblySource Create(string gameFolder, string? oxideCorePath, string? projectOxideCorePath)
    {
        IAssemblySource game = new DiskAssemblyStore(gameFolder);
        if (string.IsNullOrWhiteSpace(oxideCorePath))
        {
            return game;
        }

        // The file the engine asks for: the project's own path for Oxide.Core, or the default name. A folder is taken to hold Oxide.Core.dll.
        var file = Directory.Exists(oxideCorePath) ? Path.Combine(oxideCorePath, _defaultOxideCore) : oxideCorePath;

        return new FileOverlaySource(game, projectOxideCorePath ?? _defaultOxideCore, file);
    }
}
