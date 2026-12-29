using Microsoft.Extensions.Logging;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The log lines of a patch run (source-generated, so a disabled level costs nothing). One line per hook, as the legacy log.
/// </summary>
internal static partial class PatchEngineLog
{
    /// <summary>
    /// Logs a hook's result: Information when applied, Warning when skipped, Error when it failed.
    /// </summary>
    public static void Hook(ILogger logger, HookOutcome outcome, string hook, string type, string method, string? reason)
    {
        switch (outcome)
        {
            case HookOutcome.Applied:
                HookApplied(logger, hook, type, method);
                break;
            case HookOutcome.Skipped:
                HookSkipped(logger, hook, reason ?? string.Empty);
                break;
            default:
                HookFailed(logger, hook, reason ?? string.Empty);
                break;
        }
    }

    /// <summary>
    /// Logs a modifier's result: Debug when applied (there are many), Warning when skipped, Error when it failed.
    /// </summary>
    public static void Modifier(ILogger logger, HookOutcome outcome, string modifier, string? reason)
    {
        switch (outcome)
        {
            case HookOutcome.Applied:
                ModifierApplied(logger, modifier);
                break;
            case HookOutcome.Skipped:
                ModifierSkipped(logger, modifier, reason ?? string.Empty);
                break;
            default:
                ModifierFailed(logger, modifier, reason ?? string.Empty);
                break;
        }
    }

    /// <summary>
    /// Logs a new field's result: Information when added, Warning when skipped, Error when it failed.
    /// </summary>
    public static void Field(ILogger logger, HookOutcome outcome, string field, string assembly, string? reason)
    {
        switch (outcome)
        {
            case HookOutcome.Applied:
                FieldApplied(logger, field, assembly);
                break;
            case HookOutcome.Skipped:
                FieldSkipped(logger, field, reason ?? string.Empty);
                break;
            default:
                FieldFailed(logger, field, reason ?? string.Empty);
                break;
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Loaded assembly {Assembly}")]
    public static partial void AssemblyLoaded(ILogger logger, string assembly);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "Cannot patch assembly {Assembly}: {Problem}")]
    public static partial void AssemblyUnusable(ILogger logger, string assembly, string problem);

    [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "Applied hook {Hook} to {Type}::{Method}")]
    private static partial void HookApplied(ILogger logger, string hook, string type, string method);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning, Message = "Ignored hook {Hook}: {Reason}")]
    private static partial void HookSkipped(ILogger logger, string hook, string reason);

    [LoggerMessage(EventId = 12, Level = LogLevel.Error, Message = "Failed to apply hook {Hook}: {Reason}")]
    private static partial void HookFailed(ILogger logger, string hook, string reason);

    [LoggerMessage(EventId = 20, Level = LogLevel.Debug, Message = "Applied modifier {Modifier}")]
    private static partial void ModifierApplied(ILogger logger, string modifier);

    [LoggerMessage(EventId = 21, Level = LogLevel.Warning, Message = "Ignored modifier {Modifier}: {Reason}")]
    private static partial void ModifierSkipped(ILogger logger, string modifier, string reason);

    [LoggerMessage(EventId = 22, Level = LogLevel.Error, Message = "Failed to apply modifier {Modifier}: {Reason}")]
    private static partial void ModifierFailed(ILogger logger, string modifier, string reason);

    [LoggerMessage(EventId = 30, Level = LogLevel.Information, Message = "Added new field {Field} to {Assembly}")]
    private static partial void FieldApplied(ILogger logger, string field, string assembly);

    [LoggerMessage(EventId = 31, Level = LogLevel.Warning, Message = "Ignored new field {Field}: {Reason}")]
    private static partial void FieldSkipped(ILogger logger, string field, string reason);

    [LoggerMessage(EventId = 32, Level = LogLevel.Error, Message = "Failed to add new field {Field}: {Reason}")]
    private static partial void FieldFailed(ILogger logger, string field, string reason);

    [LoggerMessage(EventId = 40, Level = LogLevel.Information, Message = "Moved {Count} early return(s) out of a protected block in {Method}")]
    public static partial void ReturnsMoved(ILogger logger, int count, string method);

    [LoggerMessage(EventId = 41, Level = LogLevel.Error, Message = "{Message}")]
    public static partial void Problem(ILogger logger, string message);

    [LoggerMessage(EventId = 42, Level = LogLevel.Warning, Message = "{Message}")]
    public static partial void Warning(ILogger logger, string message);

    [LoggerMessage(EventId = 43, Level = LogLevel.Information, Message = "Verified {Count} hooked method(s) of {Assembly}; {RolledBack} restored to their original body")]
    public static partial void Verified(ILogger logger, int count, string assembly, int rolledBack);

    [LoggerMessage(EventId = 50, Level = LogLevel.Information, Message = "Wrote {Path}")]
    public static partial void Written(ILogger logger, string path);

    [LoggerMessage(EventId = 51, Level = LogLevel.Information, Message = "Applied {Applied} of {Total} hooks; {Problems} problem(s), {Warnings} warning(s)")]
    public static partial void Finished(ILogger logger, int applied, int total, int problems, int warnings);
}
