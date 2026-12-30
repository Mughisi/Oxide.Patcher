using System.Globalization;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;

namespace Oxide.Patcher.Serialization;

/// <summary>
/// Random layered projects for the legacy export tests, and what each patcher makes of one, kept apart from the code under test.
/// </summary>
internal static class OpjV1ExportShapes
{
    public const string Assembly = "Game.dll";

    /// <summary>
    /// A random stack of layers whose hooks all sit on <paramref name="methods"/>: overrides, re-targets, clones across layers, flags, disabled hooks, cycles, every hook kind.
    /// </summary>
    /// <param name="random">The source of the shape.</param>
    /// <param name="prefix">Starts every hook name.</param>
    /// <param name="methods">The methods of <c>Holder</c> to hook.</param>
    /// <param name="plain">True leaves out what the format cannot carry: original indexes, wide operands, flags and cycles.</param>
    /// <returns>The hooks of each layer, lowest first.</returns>
    public static List<List<HookDefinition>> RandomLayers(Random random, string prefix, string[] methods, bool plain = false)
    {
        var layers = new List<List<HookDefinition>>();
        var known = new Dictionary<string, HookDefinition>(StringComparer.Ordinal);
        var depth = random.Next(1, 4);
        for (var l = 0; l < depth; l++)
        {
            var layer = new List<HookDefinition>();
            var count = random.Next(1, 6);
            for (var i = 0; i < count; i++)
            {
                var candidates = known.Values.Where(k => layer.TrueForAll(h => h.Id != k.Id)).OrderBy(static h => h.Name, StringComparer.Ordinal).ToList();
                HookDefinition hook;
                if (l > 0 && candidates.Count > 0 && random.Next(100) < 45)
                {
                    hook = candidates[random.Next(candidates.Count)] with { Order = random.Next(6), Disabled = random.Next(100) < 15 };
                    hook = Move(hook, random.Next(15));
                    if (!plain && random.Next(100) < 15)
                    {
                        hook = hook with { Signature = SignatureOf(methods[random.Next(methods.Length)]) };
                    }

                    if (!plain && random.Next(100) < 8)
                    {
                        hook = hook with { BaseHookName = known.Keys.Order(StringComparer.Ordinal).ElementAt(random.Next(known.Count)) };
                    }
                }
                else
                {
                    hook = Fresh(random, prefix + known.Count.ToString(CultureInfo.InvariantCulture), methods[random.Next(methods.Length)], plain);
                    if (known.Count > 0 && random.Next(100) < 45)
                    {
                        var parent = known.Values.OrderBy(static h => h.Name, StringComparer.Ordinal).ElementAt(random.Next(known.Count));
                        hook = hook with { BaseHookName = parent.Name, Signature = plain || random.Next(100) < 85 ? parent.Signature : hook.Signature };
                    }

                    hook = hook with { Id = new HookId("id-" + hook.Name) };
                }

                known[hook.Name] = hook;
                layer.Add(hook);
            }

            layers.Add(layer);
        }

        return layers;
    }

    public static Project ProjectOf(IReadOnlyList<List<HookDefinition>> layers) =>
        new("Shapes", "unused", null,
            [.. layers.Select(static (hooks, i) => new Layer("layer" + i.ToString(CultureInfo.InvariantCulture), i == 0 ? LayerRole.Base : LayerRole.Custom, false, null, [new Manifest(Assembly, [.. hooks], [], [])]))]);

    public static MethodSignature SignatureOf(string method) => PatchEngineFixture.Signature(method, parameters: "System.Int32");

    public static SimpleHook Simple(string method, string name, int index, int order = 0, string? baseHook = null, bool flagged = false) =>
        PatchEngineFixture.Simple(Assembly, "Holder", SignatureOf(method), name, index, order, baseHook, flagged);

    /// <summary>
    /// A Modify hook that inserts <c>ldstr name; pop</c>.
    /// </summary>
    public static ModifyHook Modify(string method, string name, int index, int order = 0) =>
        PatchEngineFixture.Modify(Assembly, "Holder", SignatureOf(method), name, index, [new InstructionData("ldstr", OpType.String, name, false), new InstructionData("pop", OpType.None, null, false)], order);

    /// <summary>
    /// A Modify hook with an operand v1 has no words for; it inserts two instructions.
    /// </summary>
    public static ModifyHook Wide(string method, string name, int index, int order = 0) =>
        Modify(method, name, index, order) with { Instructions = [new InstructionData("ldc_r8", OpType.Double, 1.5, false), new InstructionData("pop", OpType.None, null, false)] };

    private static HookDefinition Fresh(Random random, string name, string method, bool plain)
    {
        var index = random.Next(15);
        var order = random.Next(6);
        var indexBase = !plain && random.Next(100) < 12 ? IndexBase.Original : IndexBase.Modified;
        var flagged = !plain && random.Next(100) < 10;
        HookDefinition hook = random.Next(20) switch
        {
            0 or 1 => new InitOxideHook(default, name, name, null, null, Assembly, "Holder", SignatureOf(method), "hash", flagged, null, null, order, null) { InjectionIndex = index, IndexBase = indexBase },
            < 7 => Modify(method, name, index, order) with { IndexBase = indexBase, Flagged = flagged, RemoveCount = random.Next(3) },
            7 => Modify(method, name, index, order) with { Flagged = flagged, RemoveCount = random.Next(2), Instructions = [] },
            8 when !plain => Wide(method, name, index, order) with { IndexBase = indexBase, Flagged = flagged },
            _ => Simple(method, name, index, order, flagged: flagged) with { IndexBase = indexBase }
        };

        return hook;
    }

    private static HookDefinition Move(HookDefinition hook, int index) => hook switch
    {
        SimpleHook simple => simple with { InjectionIndex = index },
        ModifyHook modify => modify with { InjectionIndex = index },
        InitOxideHook init => init with { InjectionIndex = index },
        _ => hook
    };

    // ---------------------------------------------------------------- what a list of hooks makes of a method

    /// <summary>
    /// The body of a method as names: <c>o3</c> is original instruction 3, <c>X:1</c> the second instruction of hook X.
    /// </summary>
    public sealed class Body
    {
        public List<string> Instructions { get; } = [.. Enumerable.Range(0, 60).Select(static i => "o" + i.ToString(CultureInfo.InvariantCulture))];

        /// <summary>
        /// What each hook removed.
        /// </summary>
        public Dictionary<string, List<string>> Removed { get; } = new(StringComparer.Ordinal);

        public bool Apply(HookDefinition hook)
        {
            var (index, indexBase, remove, insert) = hook switch
            {
                SimpleHook s => (s.InjectionIndex, s.IndexBase, 0, 3),
                ModifyHook m => (m.InjectionIndex, m.IndexBase, m.RemoveCount, m.Instructions.Length),
                InitOxideHook i => (i.InjectionIndex, i.IndexBase, 0, 1),
                CSharpHook c => (c.InjectionIndex, IndexBase.Modified, c.ReplaceCount, 1),
                _ => throw new InvalidOperationException()
            };
            if (indexBase == IndexBase.Original)
            {
                index = Instructions.IndexOf("o" + index.ToString(CultureInfo.InvariantCulture));
            }

            if (index < 0 || index + remove >= Instructions.Count)
            {
                return false;
            }

            Removed[hook.Name] = Instructions.GetRange(index, remove);
            Instructions.RemoveRange(index, remove);
            Instructions.InsertRange(index, Enumerable.Range(0, insert).Select(i => hook.Name + ":" + i.ToString(CultureInfo.InvariantCulture)));

            return true;
        }
    }

    /// <summary>
    /// This patcher on a merged project: method by method, a hook only behind its applied base, nothing below a flag.
    /// </summary>
    public static Dictionary<string, Body> ThisPatcher(ResolvedProject project)
    {
        var hooks = project.Manifests.Single().Hooks.Select(static h => h.Hook).ToList();
        var byName = hooks.ToDictionary(static h => h.Name, StringComparer.Ordinal);
        var bodies = new Dictionary<string, Body>(StringComparer.Ordinal);
        var applied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var method in hooks.Where(h => !BelowFlag(h)).GroupBy(static h => h.Signature.Name))
        {
            var body = bodies[method.Key] = new Body();
            foreach (var hook in method)
            {
                if ((hook.BaseHookName is not { } name || !byName.ContainsKey(name) || applied.Contains(name)) && body.Apply(hook))
                {
                    applied.Add(hook.Name);
                }
            }
        }

        return bodies;

        bool BelowFlag(HookDefinition hook)
        {
            var steps = 0;
            for (var current = hook; current is not null && steps++ <= hooks.Count; current = current.BaseHookName is { } name ? byName.GetValueOrDefault(name) : null)
            {
                if (current.Flagged)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// The old patcher on the hooks of a file, written after <c>Project.Load</c>, <c>Patcher.Patch</c>, <c>Patcher.InjectHook</c> and <c>Hook.PreparePatch</c>. Throws where it throws.
    /// </summary>
    public static Dictionary<string, Body> OldPatcher(IReadOnlyList<HookDefinition> hooks)
    {
        var baseOf = hooks.Where(static h => !string.IsNullOrEmpty(h.BaseHookName))
            .Select(h => (Hook: h, Base: hooks.FirstOrDefault(x => x.Name == h.BaseHookName)))
            .Where(static p => p.Base is not null)
            .ToDictionary(static p => p.Hook.Name, static p => p.Base!, StringComparer.Ordinal);
        var cloneOf = hooks.Where(h => baseOf.ContainsKey(h.Name)).ToDictionary(h => baseOf[h.Name].Name, StringComparer.Ordinal);
        var bodies = new Dictionary<string, Body>(StringComparer.Ordinal);
        foreach (var hook in hooks)
        {
            var isBase = cloneOf.TryGetValue(hook.Name, out var clone);
            if (isBase && !hook.Flagged && !clone!.Flagged)
            {
                continue;
            }

            if ((baseOf.TryGetValue(hook.Name, out var parent) && parent.Flagged) || hook.Flagged)
            {
                continue;
            }

            if (!bodies.TryGetValue(hook.Signature.Name, out var body))
            {
                body = bodies[hook.Signature.Name] = new Body();
            }

            Prepare(hook, body, 0);
            body.Apply(hook);
        }

        return bodies;

        void Prepare(HookDefinition hook, Body body, int level)
        {
            if (level > hooks.Count)
            {
                throw new InvalidOperationException("stack overflow");
            }

            if (baseOf.TryGetValue(hook.Name, out var parent))
            {
                Prepare(parent, body, level + 1);
                body.Apply(parent);
            }
        }
    }
}
