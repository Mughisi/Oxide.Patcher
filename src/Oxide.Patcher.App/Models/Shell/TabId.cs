using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Shell;

/// <summary>
/// What a tab of the editor is about; at most one tab per identity is open.
/// </summary>
/// <param name="Kind">What the tab shows.</param>
/// <param name="Value">What tells one tab of the kind from another. Made by the factory methods; the hook's id for a hook tab.</param>
public readonly record struct TabId(TabKind Kind, string Value)
{
    // A character no name in an assembly is written with, so that the parts cannot run into each other.
    private const char _separator = '\u001f';

    /// <summary>
    /// The identity of the tab of the project settings; there is one.
    /// </summary>
    public static TabId Settings { get; } = new(TabKind.Settings, string.Empty);

    /// <summary>
    /// The identity of the tab of the game update review; there is one.
    /// </summary>
    public static TabId UpdateReview { get; } = new(TabKind.UpdateReview, string.Empty);

    /// <summary>
    /// The identity of the tab of a hook.
    /// </summary>
    /// <param name="id">The hook.</param>
    /// <returns>The identity.</returns>
    public static TabId ForHook(HookId id) => new(TabKind.Hook, id.Value);

    /// <summary>
    /// The identity of the tab of a method: the assembly (whatever its letter case), the type and the whole signature, so that overloads and methods that differ
    /// only in what they return have tabs of their own.
    /// </summary>
    /// <param name="key">The method.</param>
    /// <returns>The identity.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> names no method.</exception>
    public static TabId ForMethod(MethodKey key)
    {
        ArgumentNullException.ThrowIfNull(key.AssemblyName, nameof(key));
        ArgumentNullException.ThrowIfNull(key.TypeName, nameof(key));
        ArgumentNullException.ThrowIfNull(key.Signature, nameof(key));

        var signature = key.Signature;
        var parameters = signature.Parameters.IsDefault ? [] : signature.Parameters;

        return new TabId(
            TabKind.Method,
            string.Join(_separator, [key.AssemblyName.ToUpperInvariant(), key.TypeName, signature.Exposure.ToString(), signature.ReturnType, signature.Name, .. parameters]));
    }

    /// <summary>
    /// The identity of the tab of a type.
    /// </summary>
    /// <param name="assembly">The assembly file name; its letter case does not matter.</param>
    /// <param name="typeFullName">The Cecil full name of the type.</param>
    /// <returns>The identity.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static TabId ForType(string assembly, string typeFullName)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(typeFullName);

        return new TabId(TabKind.Type, string.Join(_separator, assembly.ToUpperInvariant(), typeFullName));
    }
}
