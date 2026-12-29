namespace Oxide.Patcher.Diagnostics;

/// <summary>
/// An <see cref="IDiagnosticSink"/> that keeps every diagnostic in the order it was reported.
/// </summary>
/// <remarks>Not thread-safe: report from one thread only.</remarks>
public sealed class DiagnosticList : IDiagnosticSink
{
    private readonly List<Diagnostic> _items = [];

    /// <summary>
    /// The diagnostics reported so far, in report order.
    /// </summary>
    public IReadOnlyList<Diagnostic> Items => _items;

    /// <summary>
    /// True when at least one reported diagnostic has <see cref="Severity.Error"/>.
    /// </summary>
    public bool HasErrors => _items.Exists(static d => d.Severity == Severity.Error);

    /// <inheritdoc />
    public void Report(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        _items.Add(diagnostic);
    }
}
