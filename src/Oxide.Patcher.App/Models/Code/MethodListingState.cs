using Oxide.Patcher.App.ViewModels.Code;

namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// What <see cref="MethodListingViewModel"/> shows.
/// </summary>
public enum MethodListingState
{
    /// <summary>
    /// The method is being looked up (also the state before <see cref="MethodListingViewModel.LoadCommand"/> first runs). There are no rows.
    /// </summary>
    Loading,

    /// <summary>
    /// The rows are there. A method that has no body is ready too, with no rows and a <see cref="MethodListingViewModel.Message"/>.
    /// </summary>
    Ready,

    /// <summary>
    /// The project has no game folder, or the folder does not exist. There are no rows; <see cref="MethodListingViewModel.Message"/> says which.
    /// </summary>
    GameFolderNotSet,

    /// <summary>
    /// The game folder is there but its assembly, the type or the method of the hook is not (or the assembly cannot be read). There are no rows.
    /// </summary>
    MethodNotFound,

    /// <summary>
    /// Reading the method went wrong; <see cref="MethodListingViewModel.Message"/> has the reason. There are no rows.
    /// </summary>
    Failed,
}
