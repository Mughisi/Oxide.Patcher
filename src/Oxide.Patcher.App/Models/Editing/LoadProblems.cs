using Oxide.Patcher.Diagnostics;

namespace Oxide.Patcher.App.Models.Editing;

/// <summary>
/// Which findings of a load say that something is missing, and how one is listed for the user.
/// </summary>
internal static class LoadProblems
{
    /// <summary>
    /// Whether a finding of the load or the merge says that something of the project is not in the merged project: every error (an entry or a whole layer file that was skipped, a hook
    /// dropped for its name) and the warnings that skip something.
    /// </summary>
    /// <param name="diagnostic">The finding.</param>
    /// <returns>True when something is missing.</returns>
    public static bool MeansSomethingIsMissing(Diagnostic diagnostic) =>
        diagnostic.Severity == Severity.Error
        || diagnostic.Code is DiagnosticCodes.RetiredReturnBehavior or DiagnosticCodes.DuplicateHookInLayer
        // The same code is used for a game folder on the network, which is only not checked; the one about a layer says where its entry is.
        || (diagnostic.Code == DiagnosticCodes.NetworkLayerPathRefused && diagnostic.Line is not null);

    /// <summary>
    /// The finding in one line, with the name of the file it is about in front.
    /// </summary>
    /// <param name="diagnostic">The finding.</param>
    /// <returns>The line.</returns>
    public static string Describe(Diagnostic diagnostic)
    {
        var message = string.Join(' ', diagnostic.Message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        return string.IsNullOrEmpty(diagnostic.Source) ? message : $"{Path.GetFileName(diagnostic.Source)}: {message}";
    }
}
