using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// Proposes methods for a hook whose method is gone, each with a confidence:
/// <list type="bullet">
/// <item>the same name and parameters with another exposure in the same type (0.9), or in another type (0.85, 0.8 with another exposure);</item>
/// <item>a method of any name and type whose body has the hook's stored hash: renamed or moved but unchanged (0.95 in the same type, 0.9 elsewhere);</item>
/// <item>the same name in the same type with other parameters (0.6);</item>
/// <item>a method of the same type, or of the same name elsewhere, that contains the hook's stored context (0.7 times the re-anchoring confidence).</item>
/// </list>
/// A method that is several of these keeps its best. The order is deterministic: confidence, then type name, method name and parameters.
/// </summary>
/// <remarks>
/// The hash index of an assembly is built once and kept for this finder's lifetime (one finder per review). Bodies that cannot be read are skipped.
/// </remarks>
public sealed class CandidateFinder : ICandidateFinder
{
    /// <summary>
    /// The most candidates returned for one hook.
    /// </summary>
    public const int MaxCandidates = 10;

    private readonly IReanchorer _reanchorer;
    private readonly ConditionalWeakTable<AssemblyDefinition, MethodIndex> _indexes = [];

    /// <summary>
    /// Creates a finder that scores similar bodies with a <see cref="Reanchorer"/>.
    /// </summary>
    public CandidateFinder()
        : this(new Reanchorer())
    {
    }

    /// <summary>
    /// Creates a finder.
    /// </summary>
    /// <param name="reanchorer">Scores how well a method contains the hook's stored context.</param>
    public CandidateFinder(IReanchorer reanchorer)
    {
        ArgumentNullException.ThrowIfNull(reanchorer);

        _reanchorer = reanchorer;
    }

    /// <inheritdoc />
    public ImmutableArray<MethodCandidate> Find(HookDefinition hook, AssemblyDefinition assembly)
    {
        ArgumentNullException.ThrowIfNull(hook);
        ArgumentNullException.ThrowIfNull(assembly);

        var index = _indexes.GetValue(assembly, static a => new MethodIndex(a));
        var found = new Dictionary<MethodDefinition, (double Confidence, string Reason)>(ReferenceEqualityComparer.Instance);
        void Offer(MethodDefinition method, double confidence, string reason)
        {
            if (IsTheHookedMethod(hook, method))
            {
                return;
            }

            if (!found.TryGetValue(method, out var known) || known.Confidence < confidence)
            {
                found[method] = (confidence, reason);
            }
        }

        foreach (var method in index.Named(hook.Signature.Name))
        {
            var sameType = method.DeclaringType.FullName == hook.TypeName;
            var signature = MethodSignatures.Of(method);
            if (signature.Parameters.SequenceEqual(hook.Signature.Parameters, StringComparer.Ordinal))
            {
                var sameExposure = signature.Exposure == hook.Signature.Exposure;
                if (sameType)
                {
                    Offer(method, 0.9, $"same name and parameters, exposure now {signature.Exposure.ToString().ToLowerInvariant()}");
                }
                else
                {
                    Offer(method, sameExposure ? 0.85 : 0.8, sameExposure ? "same name and signature in another type" : "same name and parameters in another type, another exposure");
                }
            }
            else if (sameType)
            {
                Offer(method, 0.6, "same name in the same type, other parameters");
            }
        }

        if (!string.IsNullOrEmpty(hook.MsilHash))
        {
            foreach (var method in index.WithHash(hook.MsilHash))
            {
                var sameType = method.DeclaringType.FullName == hook.TypeName;
                Offer(method, sameType ? 0.95 : 0.9, sameType ? "identical body (the stored hash) under another name" : "identical body (the stored hash) in another type");
            }
        }

        if (ContextFingerprint.IsReadable(hook.ContextFingerprint))
        {
            foreach (var method in index.OfType(hook.TypeName).Concat(index.Named(hook.Signature.Name)).Distinct())
            {
                var proposals = Proposals(hook, method);
                if (!proposals.IsDefaultOrEmpty)
                {
                    var best = proposals[0];
                    Offer(method, 0.7 * best.Confidence, $"the hook's context matches at index {best.InjectionIndex} ({best.Reason})");
                }
            }
        }

        return
        [
            .. found
                .Select(f => new MethodCandidate(f.Key.DeclaringType.FullName, MethodSignatures.Of(f.Key), f.Value.Confidence, f.Value.Reason))
                .OrderByDescending(c => c.Confidence)
                .ThenBy(c => c.TypeName, StringComparer.Ordinal)
                .ThenBy(c => c.Signature.Name, StringComparer.Ordinal)
                .ThenBy(c => string.Join(',', c.Signature.Parameters), StringComparer.Ordinal)
                .ThenBy(c => c.Signature.Exposure)
                .Take(MaxCandidates),
        ];
    }

    private ImmutableArray<AnchorProposal> Proposals(HookDefinition hook, MethodDefinition method)
    {
        try
        {
            return method.HasBody ? _reanchorer.Propose(hook, AnchorBody.Of(method)) : [];
        }
#pragma warning disable CA1031 // A body Cecil cannot read is not a candidate; the search goes on.
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
#pragma warning restore CA1031
        {
            return [];
        }
    }

    private static bool IsTheHookedMethod(HookDefinition hook, MethodDefinition method)
    {
        if (method.DeclaringType.FullName != hook.TypeName)
        {
            return false;
        }

        var signature = MethodSignatures.Of(method);

        return signature.Exposure == hook.Signature.Exposure && signature.Name == hook.Signature.Name &&
            signature.Parameters.SequenceEqual(hook.Signature.Parameters, StringComparer.Ordinal);
    }

    /// <summary>
    /// The methods of one assembly by name, by declaring type and (built on first use) by body hash.
    /// </summary>
    private sealed class MethodIndex
    {
        private readonly Dictionary<string, List<MethodDefinition>> _byName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<MethodDefinition>> _byType = new(StringComparer.Ordinal);
        private readonly Lazy<Dictionary<string, List<MethodDefinition>>> _byHash;

        public MethodIndex(AssemblyDefinition assembly)
        {
            var all = new List<MethodDefinition>();
            foreach (var module in assembly.Modules)
            {
                foreach (var type in module.GetTypes())
                {
                    foreach (var method in type.Methods)
                    {
                        all.Add(method);
                        Add(_byName, method.Name, method);
                        Add(_byType, type.FullName, method);
                    }
                }
            }

            _byHash = new Lazy<Dictionary<string, List<MethodDefinition>>>(() => HashAll(all));
        }

        public List<MethodDefinition> Named(string name) => _byName.TryGetValue(name, out var list) ? list : [];

        public List<MethodDefinition> OfType(string typeName) => _byType.TryGetValue(typeName, out var list) ? list : [];

        public List<MethodDefinition> WithHash(string hash) => _byHash.Value.TryGetValue(hash, out var list) ? list : [];

        private static Dictionary<string, List<MethodDefinition>> HashAll(List<MethodDefinition> methods)
        {
            var byHash = new Dictionary<string, List<MethodDefinition>>(StringComparer.Ordinal);
            foreach (var method in methods)
            {
                string hash;
                try
                {
                    hash = MethodHasher.Hash(method);
                }
#pragma warning disable CA1031 // A body Cecil cannot read has no hash; the others are still indexed.
                catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
                {
                    continue;
                }

                if (hash.Length > 0)
                {
                    Add(byHash, hash, method);
                }
            }

            return byHash;
        }

        private static void Add(Dictionary<string, List<MethodDefinition>> index, string key, MethodDefinition method)
        {
            if (!index.TryGetValue(key, out var list))
            {
                index[key] = list = [];
            }

            list.Add(method);
        }
    }
}
