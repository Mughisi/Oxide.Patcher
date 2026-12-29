using Oxide.Patcher.App.Services;
using Oxide.Patcher.Layers.Models;

namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// What <see cref="IUpdateCheckService"/> checks.
/// </summary>
/// <param name="Project">The merged project to check, as a patch run would apply it (without the disabled hooks).</param>
/// <param name="GameFolder">The folder of the game's managed assemblies; only read.</param>
/// <param name="OxideCorePath">
/// Where Oxide.Core is: the path of <c>Oxide.Core.dll</c> or of a folder that holds it. Null uses the game folder's own Oxide.Core
/// (at the path the project names, or <c>Oxide.Core.dll</c>). It is only ever read.
/// </param>
public sealed record UpdateCheckRequest(ResolvedProject Project, string GameFolder, string? OxideCorePath);
