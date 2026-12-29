using Oxide.Patcher.App.Editing;

namespace Oxide.Patcher.App.Models.Shell;

/// <summary>
/// What a run of <see cref="ProjectSaveFlow"/> came to.
/// </summary>
/// <param name="Completed">True when the file was written; false when the user backed out or the run failed (<paramref name="Error"/> says why when it failed).</param>
/// <param name="Error">What went wrong, in one line; null when nothing did (backing out is not an error).</param>
/// <param name="Notice">Something the user should know although it went well, in one line; null when there is nothing.</param>
public sealed record SaveOutcome(bool Completed, string? Error = null, string? Notice = null)
{
    /// <summary>
    /// The user backed out; nothing was written and there is nothing to report.
    /// </summary>
    internal static SaveOutcome Cancelled { get; } = new(false);

    /// <summary>
    /// The run failed with <paramref name="message"/>.
    /// </summary>
    internal static SaveOutcome Failed(string message) => new(false, message);
}
