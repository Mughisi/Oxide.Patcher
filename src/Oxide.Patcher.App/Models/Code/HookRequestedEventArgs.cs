using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// A request to make a new hook in a method; see <see cref="MethodCodeViewModel.HookRequested"/>.
/// </summary>
/// <param name="method">The method.</param>
/// <param name="row">Where the hook goes; null for the start of the method.</param>
/// <param name="version">The body <paramref name="row"/> counts.</param>
/// <param name="bodyHash">The hash of the game's body that was read; null when none was.</param>
/// <param name="preview">The method with its hooks as it was shown; null for <see cref="CodeVersion.Original"/>.</param>
public sealed class HookRequestedEventArgs(MethodKey method, int? row, CodeVersion version = CodeVersion.Original, string? bodyHash = null, MethodPreview? preview = null) : EventArgs
{
    /// <summary>
    /// The method the hook goes into.
    /// </summary>
    public MethodKey Method { get; } = method;

    /// <summary>
    /// The instruction the hook goes in front of, counted in the body <see cref="Version"/> names; null for the start of the method.
    /// </summary>
    public int? Row { get; } = row;

    /// <summary>
    /// The body the row was picked in: the method with every hook applied, or the game's own.
    /// </summary>
    public CodeVersion Version { get; } = version;

    /// <summary>
    /// The hash of the game's body that was read when the hook was asked for (Core's <c>MethodHasher.Hash</c>); null when none was.
    /// </summary>
    public string? BodyHash { get; } = bodyHash;

    /// <summary>
    /// The rows <see cref="Row"/> counts for <see cref="CodeVersion.WithHooks"/>; null for the game's own body.
    /// </summary>
    public MethodPreview? Preview { get; } = preview;
}
