using System.Runtime.CompilerServices;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;

namespace Oxide.Patcher.Patching;

/// <summary>
/// Builds the <see cref="AssemblyIndex"/> of each assembly on first use and keeps it. The index is a snapshot of the type table, so no types may be added after that.
/// </summary>
internal sealed class AssemblyIndexCache
{
    private readonly ConditionalWeakTable<AssemblyDefinition, AssemblyIndex> _indexes = [];

    /// <summary>
    /// Gets the index of <paramref name="assembly"/>, building it on first use.
    /// </summary>
    /// <param name="assembly">The assembly. It must stay open while the index is used.</param>
    /// <returns>The index.</returns>
    public AssemblyIndex For(AssemblyDefinition assembly) => _indexes.GetValue(assembly, static a => new AssemblyIndex(a));
}
