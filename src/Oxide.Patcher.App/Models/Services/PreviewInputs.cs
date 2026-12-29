using System.Collections.Immutable;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// Everything a preview of a method is made from but the game's files: two previews with equal inputs show the same code. The hook it stops in front of is not part of
/// it (moving or editing that hook changes nothing of the code before it).
/// </summary>
internal sealed class PreviewInputs : IEquatable<PreviewInputs>
{
    private readonly string _folder;
    private readonly MethodKey _method;
    private readonly HookId? _before;
    private readonly bool _through;
    private readonly string? _oxideCorePath;
    private readonly ImmutableArray<HookDefinition> _earlier;
    private readonly ImmutableArray<NewField> _fields;
    private readonly ImmutableArray<ModifierDefinition> _modifiers;

    private PreviewInputs(string folder, MethodKey method, HookId? before, bool through, ResolvedProject merged)
    {
        _through = through;
        _folder = folder;
        _method = method;
        _before = before;
        _oxideCorePath = merged.Project.OxideCorePath;
        _earlier = HooksThatMatter(merged, method, before, through);
        _fields = [.. merged.Manifests.SelectMany(static manifest => manifest.Fields)];
        _modifiers = [.. merged.Manifests.SelectMany(static manifest => manifest.Modifiers)];
    }

    /// <summary>
    /// The game folder the preview reads.
    /// </summary>
    public string Folder => _folder;

    /// <summary>
    /// The inputs of a preview of <paramref name="method"/> in front of <paramref name="before"/>.
    /// </summary>
    /// <param name="merged">The merged project, with the hook <paramref name="before"/> switched on and not flagged.</param>
    /// <param name="folder">The game folder.</param>
    /// <param name="method">The method.</param>
    /// <param name="before">The hook the preview stops in front of; null for every hook.</param>
    /// <param name="through">True for a preview that has <paramref name="before"/> in it.</param>
    /// <returns>The inputs.</returns>
    public static PreviewInputs Of(ResolvedProject merged, string folder, MethodKey method, HookId? before, bool through = false) => new(folder, method, before, through, merged);

    public bool Equals(PreviewInputs? other) =>
        other is not null
        && string.Equals(_folder, other._folder, StringComparison.OrdinalIgnoreCase)
        && _method == other._method
        && _before == other._before
        && _through == other._through
        && string.Equals(_oxideCorePath, other._oxideCorePath, StringComparison.Ordinal)
        && _earlier.SequenceEqual(other._earlier)
        && _fields.SequenceEqual(other._fields)
        && _modifiers.SequenceEqual(other._modifiers);

    public override bool Equals(object? obj) => Equals(obj as PreviewInputs);

    public override int GetHashCode() => HashCode.Combine(_method, _before, _earlier.Length);

    // The hooks a preview runs, as MethodPreviewer picks them: those of the method in front of the one it stops at, and the hooks these build on, each with the hooks
    // in front of it on its own method.
    private static ImmutableArray<HookDefinition> HooksThatMatter(ResolvedProject merged, MethodKey method, HookId? before, bool through)
    {
        var manifest = merged.Manifests.FirstOrDefault(m => string.Equals(m.AssemblyName, method.AssemblyName, StringComparison.OrdinalIgnoreCase));
        if (manifest is null)
        {
            return [];
        }

        HookDefinition[] hooks = [.. manifest.Hooks.Select(static resolved => resolved.Hook)];
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < hooks.Length; i++)
        {
            byName.TryAdd(hooks[i].Name, i);
        }

        var needed = new bool[hooks.Length];
        var pending = new Queue<int>();
        void Need(int position)
        {
            if (!needed[position])
            {
                needed[position] = true;
                pending.Enqueue(position);
            }
        }

        void NeedMethod(string typeName, MethodSignature signature, int upTo)
        {
            for (var i = 0; i <= upTo; i++)
            {
                if (hooks[i].TypeName == typeName && hooks[i].Signature with { ReturnType = signature.ReturnType } == signature)
                {
                    Need(i);
                }
            }
        }

        var last = before is null ? hooks.Length - 1 : Array.FindIndex(hooks, hook => hook.Id == before);
        if (before is not null && last >= 0)
        {
            Need(last);
        }

        NeedMethod(method.TypeName, method.Signature, last);
        while (pending.TryDequeue(out var position))
        {
            if (hooks[position].BaseHookName is { } baseName && byName.TryGetValue(baseName, out var parent))
            {
                NeedMethod(hooks[parent].TypeName, hooks[parent].Signature, parent);
            }
        }

        return [.. hooks.Where((hook, i) => needed[i] && (through || hook.Id != before))];
    }
}
