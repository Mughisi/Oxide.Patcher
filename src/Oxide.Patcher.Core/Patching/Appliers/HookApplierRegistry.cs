using System.Diagnostics.CodeAnalysis;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Patching.Appliers;

/// <summary>
/// The hook appliers of a run, by the hook record type each one handles.
/// </summary>
public sealed class HookApplierRegistry
{
    private readonly Dictionary<Type, IHookApplier> _byType;

    private HookApplierRegistry(Dictionary<Type, IHookApplier> byType) => _byType = byType;

    /// <summary>
    /// The hook types that have an applier.
    /// </summary>
    public IReadOnlyCollection<Type> HookTypes => _byType.Keys;

    /// <summary>
    /// Builds the registry.
    /// </summary>
    /// <param name="appliers">One applier per hook type.</param>
    /// <returns>The registry.</returns>
    /// <exception cref="ArgumentException">An applier is null, has no hook type, or two appliers handle the same hook type.</exception>
    public static HookApplierRegistry Create(IEnumerable<IHookApplier> appliers)
    {
        ArgumentNullException.ThrowIfNull(appliers);

        var byType = new Dictionary<Type, IHookApplier>();
        foreach (var applier in appliers)
        {
            if (applier?.HookType is not { } type)
            {
                throw new ArgumentException("Every applier must be non-null and name the hook type it handles.", nameof(appliers));
            }

            if (!byType.TryAdd(type, applier))
            {
                throw new ArgumentException($"Two appliers handle {type.Name}.", nameof(appliers));
            }
        }

        return new HookApplierRegistry(byType);
    }

    /// <summary>
    /// Finds the applier of a hook: the one registered for its exact record type.
    /// </summary>
    /// <param name="hook">The hook.</param>
    /// <param name="applier">The applier, when there is one.</param>
    /// <returns>False when no applier handles the hook's type.</returns>
    public bool TryGet(HookDefinition hook, [NotNullWhen(true)] out IHookApplier? applier)
    {
        ArgumentNullException.ThrowIfNull(hook);

        return _byType.TryGetValue(hook.GetType(), out applier);
    }
}
