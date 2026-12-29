using System.Collections.Immutable;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Layers.Models;

namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// The hooks of one manifest grouped by the method they hook, in the order each method first appears (as the engine weaves them).
/// </summary>
/// <param name="Method">The hooked method.</param>
/// <param name="Positions">Positions of its hooks in the manifest's resolved hook list, in resolved order.</param>
internal sealed record MethodGroup(MethodDefinition Method, List<int> Positions)
{
    /// <summary>
    /// Groups the hooks of <paramref name="hooks"/>; the hooks whose method is not found are returned with the reason instead.
    /// </summary>
    public static List<MethodGroup> Of(ImmutableArray<ResolvedHook> hooks, AssemblyIndex index, Dictionary<int, string> missing)
    {
        var groups = new List<MethodGroup>();
        var groupOf = new Dictionary<MethodDefinition, MethodGroup>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < hooks.Length; i++)
        {
            var hook = hooks[i].Hook;
            MethodDefinition? method;
            try
            {
                method = index.FindType(hook.TypeName) is null ? null : index.FindMethod(hook.TypeName, hook.Signature);
            }
#pragma warning disable CA1031 // Corrupt metadata fails this hook's lookup, not the others.
            catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                missing[i] = $"its method could not be looked up: {ex.GetType().Name}: {ex.Message}";
                continue;
            }

            if (method is null)
            {
                missing[i] = $"its method {hook.TypeName}::{hook.Signature.Name}({string.Join(", ", hook.Signature.Parameters)}) is not in '{hook.AssemblyName}'";
                continue;
            }

            if (!groupOf.TryGetValue(method, out var group))
            {
                groupOf[method] = group = new MethodGroup(method, []);
                groups.Add(group);
            }

            group.Positions.Add(i);
        }

        return groups;
    }
}
