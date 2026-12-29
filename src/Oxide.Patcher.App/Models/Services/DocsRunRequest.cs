using Oxide.Patcher.App.Services;
using Oxide.Patcher.Layers.Models;

namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// What <see cref="IDocsRunner"/> documents and where the file goes.
/// </summary>
/// <param name="Project">The merged project whose hooks are documented.</param>
/// <param name="GameFolder">The folder of the game's managed assemblies; only read.</param>
/// <param name="OxideCorePath">Where Oxide.Core is: the path of <c>Oxide.Core.dll</c> or of a folder that holds it; null uses the game folder's own. Only read.</param>
/// <param name="OutputPath">The docs file to write. Its folder must exist; an existing file is replaced only when the whole document was produced.</param>
public sealed record DocsRunRequest(ResolvedProject Project, string GameFolder, string? OxideCorePath, string OutputPath);
