namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// Where and why <see cref="LegacyJsonParser"/> gave up.
/// </summary>
internal readonly record struct LegacyJsonError(string Message, int Line, int Column);
