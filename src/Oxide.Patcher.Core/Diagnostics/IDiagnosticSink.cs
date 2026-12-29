namespace Oxide.Patcher.Diagnostics;

/// <summary>
/// Receives diagnostics as they are produced.
/// </summary>
public interface IDiagnosticSink
{
    /// <summary>
    /// Records <paramref name="diagnostic"/>.
    /// </summary>
    /// <param name="diagnostic">The finding to record.</param>
    void Report(Diagnostic diagnostic);
}
