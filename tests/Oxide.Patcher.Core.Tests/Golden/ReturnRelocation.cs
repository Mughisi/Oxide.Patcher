using System.Collections.Immutable;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Golden;

/// <summary>
/// The intended difference from the legacy tool on the real Rust project: the new engine moves returns out of try and catch blocks
/// (<see cref="ProtectedRegions.LeaveProtectedRegionsBeforeReturning"/>) in every hooked method, the legacy tool only in assemblies that reference <c>System.Runtime</c>.
/// A legacy-written method is brought to the new form by running the engine's own pass on it, so whatever else differs still differs.
/// </summary>
internal static class ReturnRelocation
{
    private const string _movedPrefix = "Moved ";
    private const string _movedIn = " out of a protected block in ";

    /// <summary>
    /// The engine's name of a method in its log line (<c>Type::Name</c>, nested types with <c>/</c>).
    /// </summary>
    /// <remarks>
    /// Parameterless like the engine's log line, so overloads share a label; the comparisons that need to tell overloads apart use the
    /// <c>FullName</c>-based set equality, not this label.
    /// </remarks>
    /// <param name="method">The method.</param>
    /// <returns>The name.</returns>
    public static string Label(MethodDefinition method) => $"{method.DeclaringType.FullName}::{method.Name}";

    /// <summary>
    /// The methods whose returns the engine reported moving (its information log line), in log order.
    /// </summary>
    /// <param name="messages">The engine's formatted log lines.</param>
    /// <returns>Their <see cref="Label"/>s.</returns>
    public static ImmutableArray<string> Reported(IEnumerable<string> messages) =>
        [.. messages.Where(m => m.StartsWith(_movedPrefix, StringComparison.Ordinal) && m.Contains(_movedIn, StringComparison.Ordinal))
            .Select(m => m[(m.IndexOf(_movedIn, StringComparison.Ordinal) + _movedIn.Length)..])];

    /// <summary>
    /// Runs the engine's pass on one method; asserts it found no return it cannot move (the engine would fail the run with OXP3027).
    /// </summary>
    /// <param name="method">A method of a legacy-written assembly.</param>
    /// <returns>True when a return was moved (the method changed); a method with nothing to move is left untouched.</returns>
    public static bool Apply(MethodDefinition method)
    {
        var moved = ProtectedRegions.LeaveProtectedRegionsBeforeReturning(method, out var unmovable);
        Assert.Equal(0, unmovable);

        return moved > 0;
    }

    /// <summary>
    /// Runs the pass, in memory, on every method the manifest hooks (as the engine runs it on every method it wove), and returns the methods
    /// it changed. Each hooked method must be found exactly once.
    /// </summary>
    /// <param name="assembly">A legacy-written assembly (changed in place).</param>
    /// <param name="manifest">The manifest of that assembly.</param>
    /// <returns>The changed methods.</returns>
    public static List<MethodDefinition> ApplyToHookedMethods(AssemblyDefinition assembly, ResolvedManifest manifest)
    {
        var index = new AssemblyIndex(assembly);
        var changed = new List<MethodDefinition>();
        foreach (var (type, signature) in manifest.Hooks.Select(h => (h.Hook.TypeName, h.Hook.Signature)).Distinct())
        {
            var method = Assert.Single(index.FindMethodByNameAndParameters(type, signature));
            if (Apply(method))
            {
                changed.Add(method);
            }
        }

        return changed;
    }
}
