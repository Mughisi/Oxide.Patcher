namespace Oxide.Patcher.App.Models.Patching;

/// <summary>
/// What a line of the patch log says, for the colour it is shown in. The builder knows it from what it writes; it is never read back from the text, which names can fake.
/// </summary>
public enum PatchLogKind
{
    /// <summary>
    /// The header, a diagnostic for information, a written file, the time.
    /// </summary>
    Information,

    /// <summary>
    /// A hook that was applied, or modifiers or fields that all were.
    /// </summary>
    Applied,

    /// <summary>
    /// A hook that was skipped, or modifiers or fields with one that was and none that failed.
    /// </summary>
    Skipped,

    /// <summary>
    /// A warning: a diagnostic, a cancelled run, what an earlier patch had written.
    /// </summary>
    Warning,

    /// <summary>
    /// A hook that failed, an error, or why the run failed.
    /// </summary>
    Failed,

    /// <summary>
    /// What the run came to: the result and the count of hooks.
    /// </summary>
    Total,
}
