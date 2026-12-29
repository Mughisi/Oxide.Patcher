using Mono.Cecil;

namespace Oxide.Patcher.Docs;

/// <summary>
/// Supplies the source names of a method's local variables. Without a source, or when it knows no name, a local is named after its type.
/// </summary>
public interface ILocalNameSource
{
    /// <summary>
    /// Gets the name of a local variable.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <param name="index">The index of the local in the method body.</param>
    /// <returns>The name, or null when it is not known.</returns>
    string? GetLocalName(MethodDefinition method, int index);
}
