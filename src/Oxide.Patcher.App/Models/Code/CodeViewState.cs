using Oxide.Patcher.App.ViewModels.Code;

namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// What <see cref="MethodCodeViewModel"/> shows of the code.
/// </summary>
public enum CodeViewState
{
    /// <summary>
    /// The method is being decompiled (also the state before <see cref="MethodCodeViewModel.LoadCommand"/> first runs). There is no text.
    /// </summary>
    Loading,

    /// <summary>
    /// The text is there.
    /// </summary>
    Ready,

    /// <summary>
    /// The project has no game folder, or the folder does not exist. There is no text.
    /// </summary>
    GameFolderNotSet,

    /// <summary>
    /// The game folder is there but its assembly, the type or the method is not. There is no text.
    /// </summary>
    MethodNotFound,

    /// <summary>
    /// The method has no body (abstract, interface, <c>extern</c>). There is no text and there are no instructions.
    /// </summary>
    NoBody,

    /// <summary>
    /// The method could not be decompiled, or the followed hook is gone; there is no text. The instructions are shown when they could be read.
    /// </summary>
    Failed,
}
