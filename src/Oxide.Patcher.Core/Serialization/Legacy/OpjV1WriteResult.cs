using System.Collections.Immutable;
using Oxide.Patcher.Diagnostics;

namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// The outcome of <see cref="OpjV1Writer.WriteWithDiagnostics"/>.
/// </summary>
/// <param name="Content">The legacy v1 <c>.opj</c> file contents (UTF-8, no byte order mark).</param>
/// <param name="Diagnostics">
/// One <see cref="DiagnosticCodes.LegacyExportHookSkipped"/> warning per hook that is not in <paramref name="Content"/> because the
/// file could not carry it as the project means it, and one <see cref="DiagnosticCodes.LegacyExportCloneUnlinked"/> information per clone that is in it
/// without the link to its base, in the order an author lists the hooks. Empty when everything was written as it is.
/// </param>
public sealed record OpjV1WriteResult(byte[] Content, ImmutableArray<Diagnostic> Diagnostics);
