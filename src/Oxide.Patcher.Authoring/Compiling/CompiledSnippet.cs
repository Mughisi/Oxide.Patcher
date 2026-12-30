using System.Collections.Immutable;
using Mono.Cecil;

namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// The outcome of compiling the C# code of a hook.
/// </summary>
/// <remarks>
/// <para>
/// The parameters of <see cref="Body"/> are those of the target method, in order, followed by one <c>ref</c> parameter for each local of the request.
/// It is an instance method when the target is one.
/// </para>
/// <para>
/// A call to a method of the class <c>__Marker</c> stands for "carry on with the game's code". In a method that returns a value the call has the
/// return type and is followed by <c>ret</c>. A whole-body replacement has no such call.
/// </para>
/// </remarks>
public sealed class CompiledSnippet : IDisposable
{
    private readonly AssemblyDefinition? _assembly;

    internal CompiledSnippet(AssemblyDefinition? assembly, MethodDefinition? body, ImmutableArray<SnippetDiagnostic> diagnostics, ImmutableArray<string> usedLocals)
    {
        _assembly = assembly;
        Body = body;
        Diagnostics = diagnostics;
        UsedLocals = usedLocals;
    }

    /// <summary>
    /// The compiled code, or null when there is an error. It is usable until this object is disposed.
    /// </summary>
    public MethodDefinition? Body { get; }

    /// <summary>
    /// The errors and warnings, in the order of their place in the code.
    /// </summary>
    public ImmutableArray<SnippetDiagnostic> Diagnostics { get; }

    /// <summary>
    /// The names of the request's locals that the code mentions, in the order of the request; empty when the code could not be parsed.
    /// </summary>
    public ImmutableArray<string> UsedLocals { get; }

    /// <inheritdoc />
    public void Dispose() => _assembly?.Dispose();
}
