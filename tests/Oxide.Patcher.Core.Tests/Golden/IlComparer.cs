using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Mono.Cecil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Patching;

namespace Oxide.Patcher.Golden;

/// <summary>
/// One difference between two outputs.
/// </summary>
/// <param name="Member">The member (<c>M:</c> method, <c>F:</c> field, <c>P:</c> property, <c>E:</c> event, <c>T:</c> type, <c>A:</c> the assembly), by full name; a repeated full name gets <c> #2</c>, <c> #3</c> ... in declaration order.</param>
/// <param name="Aspect">What differs: <c>body</c>, <c>attributes</c>, <c>missing</c> and so on.</param>
/// <param name="Legacy">The legacy side's text of that aspect (for a body: from the first differing line on).</param>
/// <param name="New">The new engine's text.</param>
internal sealed record MethodDiff(string Member, string Aspect, string Legacy, string New)
{
    public override string ToString() => $"{Member} [{Aspect}]\n  legacy: {Legacy}\n  new:    {New}";
}

/// <summary>
/// What a comparison of two assemblies looked at and found.
/// </summary>
/// <param name="Diffs">Every difference no <see cref="KnownDifference"/> explains.</param>
/// <param name="Members">Members compared per kind letter (<c>T</c>, <c>M</c>, <c>F</c>, <c>P</c>, <c>E</c>, <c>A</c>).</param>
/// <param name="MethodBodies">Method bodies compared (methods with a body on both sides).</param>
/// <param name="LegacySelfScopes">How many scope names of the legacy side named the assembly itself through an assembly reference (normalised).</param>
/// <param name="NewSelfScopes">The same for the new side (expected 0).</param>
/// <param name="Explained">Per known difference, how many differing aspects it explained.</param>
internal sealed record AssemblyComparison(ImmutableArray<MethodDiff> Diffs, ImmutableDictionary<char, int> Members, int MethodBodies, int LegacySelfScopes, int NewSelfScopes,
    ImmutableDictionary<string, int> Explained);

/// <summary>
/// An intended difference between the legacy output and the new one: a narrow rewrite of the two texts of one aspect. A differing aspect is
/// explained when the texts are equal after the rewrites of every known difference for that aspect; each rewrite that changed a text is counted.
/// </summary>
/// <param name="Name">The name the tests count it under.</param>
/// <param name="Aspect">The aspect it applies to (<c>body</c>, <c>references</c>, <c>attributes</c> ...).</param>
/// <param name="Rewrite">Rewrites the legacy and the new text.</param>
internal sealed record KnownDifference(string Name, string Aspect, Func<string, string, (string Legacy, string New)> Rewrite);

/// <summary>
/// Compares two patched assemblies member by member, ignoring metadata tokens, RVAs and offsets.
/// </summary>
/// <remarks>
/// Compares assembly, type and member metadata, custom attributes, the scope of every type and member, and method bodies (<see cref="IlAssert.DumpFull(MethodDefinition)"/>).
/// The one normalisation: a scope naming the assembly itself through an assembly reference (as the legacy tool writes it) is spelled as the module, on both sides,
/// and that self reference is left out of the reference list; both are counted.
/// </remarks>
internal static class IlComparer
{
    /// <summary>
    /// Compares the legacy output with the new engine's output.
    /// </summary>
    /// <param name="legacyOutput">The assembly the legacy tool wrote.</param>
    /// <param name="newOutput">The assembly the new engine wrote.</param>
    /// <returns>Every difference; empty when they are equivalent.</returns>
    public static ImmutableArray<MethodDiff> Compare(AssemblyDefinition legacyOutput, AssemblyDefinition newOutput) => CompareAssemblies(legacyOutput, newOutput).Diffs;

    /// <summary>
    /// As <see cref="Compare"/>, with what was compared and the differences the known ones explain.
    /// </summary>
    /// <param name="legacyOutput">The assembly the legacy tool wrote.</param>
    /// <param name="newOutput">The assembly the new engine wrote.</param>
    /// <param name="known">The intended differences; none when null.</param>
    /// <returns>The differences and the counts.</returns>
    public static AssemblyComparison CompareAssemblies(AssemblyDefinition legacyOutput, AssemblyDefinition newOutput, IReadOnlyList<KnownDifference>? known = null)
    {
        var legacy = new Describer(legacyOutput);
        var current = new Describer(newOutput);
        var left = legacy.Describe();
        var right = current.Describe();
        var diffs = ImmutableArray.CreateBuilder<MethodDiff>();
        var members = new Dictionary<char, int>();
        var explained = new Dictionary<string, int>(StringComparer.Ordinal);
        var bodies = 0;

        bool Explain(string aspect, string legacyText, string newText)
        {
            var used = new List<string>();
            foreach (var difference in (known ?? []).Where(k => k.Aspect == aspect))
            {
                var (l, n) = difference.Rewrite(legacyText, newText);
                if (l != legacyText || n != newText)
                {
                    used.Add(difference.Name);
                }

                (legacyText, newText) = (l, n);
            }

            if (legacyText != newText)
            {
                return false;
            }

            foreach (var name in used)
            {
                explained[name] = explained.GetValueOrDefault(name) + 1;
            }

            return true;
        }
        foreach (var (key, aspects) in left)
        {
            if (!right.TryGetValue(key, out var other))
            {
                diffs.Add(new MethodDiff(key, "missing", "present", "missing"));
                continue;
            }

            members[key[0]] = members.GetValueOrDefault(key[0]) + 1;
            foreach (var (aspect, text) in aspects)
            {
                var theirs = other.GetValueOrDefault(aspect);
                if (aspect == "body" && theirs is not null && text.Length > 0 && theirs.Length > 0)
                {
                    bodies++;
                }

                if (theirs != text && (theirs is null || !Explain(aspect, text, theirs)))
                {
                    diffs.Add(aspect == "body" ? BodyDiff(key, text, theirs ?? "<none>") : new MethodDiff(key, aspect, text, theirs ?? "<none>"));
                }
            }

            foreach (var aspect in other.Keys.Where(a => !aspects.ContainsKey(a)))
            {
                diffs.Add(new MethodDiff(key, aspect, "<none>", other[aspect]));
            }
        }

        foreach (var key in right.Keys.Where(k => !left.ContainsKey(k)))
        {
            diffs.Add(new MethodDiff(key, "missing", "missing", "present"));
        }

        return new AssemblyComparison(diffs.ToImmutable(), members.ToImmutableDictionary(), bodies, legacy.SelfScopes, current.SelfScopes, explained.ToImmutableDictionary(StringComparer.Ordinal));
    }

    /// <summary>
    /// The first differing line of two bodies and the lines after it.
    /// </summary>
    private static MethodDiff BodyDiff(string member, string legacy, string current)
    {
        var l = legacy.Split('\n');
        var n = current.Split('\n');
        var first = 0;
        while (first < l.Length && first < n.Length && l[first] == n[first])
        {
            first++;
        }

        string From(string[] lines) => $"line {first.ToString(CultureInfo.InvariantCulture)}: " + string.Join(" | ", lines.Skip(first).Take(6));

        return new MethodDiff(member, "body", From(l), From(n));
    }

    /// <summary>
    /// Turns one assembly into member keys and the text of each aspect.
    /// </summary>
    private sealed class Describer(AssemblyDefinition assembly)
    {
        private readonly string _self = assembly.Name.Name;
        private readonly string _module = assembly.MainModule.Name;

        /// <summary>
        /// Scope names normalised from an assembly reference to the assembly itself.
        /// </summary>
        public int SelfScopes { get; private set; }

        public Dictionary<string, SortedDictionary<string, string>> Describe()
        {
            var result = new Dictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
            var module = assembly.MainModule;
            var selfReferences = module.AssemblyReferences.Count(r => r.Name == _self);
            SelfScopes += selfReferences;
            result["A:" + _self] = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["name"] = assembly.Name.FullName + " " + assembly.Name.Attributes + " " + assembly.Name.HashAlgorithm,
                ["module"] = $"{module.Name} {module.Kind} {module.Runtime} {module.Architecture} {module.Attributes} {module.Characteristics} entry {module.EntryPoint?.FullName ?? "-"}",
                ["attributes"] = Attributes(assembly) + " module " + Attributes(module),
                ["security"] = Security(assembly),
                ["references"] = string.Join("; ", module.AssemblyReferences.Where(r => r.Name != _self).Select(r => r.FullName).Order(StringComparer.Ordinal)),
                ["modulereferences"] = string.Join("; ", module.ModuleReferences.Select(r => r.Name).Order(StringComparer.Ordinal)),
                ["resources"] = string.Join("; ", module.Resources.Select(Resource)),
                ["exportedtypes"] = string.Join("; ", module.ExportedTypes.Select(t => t.FullName + " @" + t.Scope?.Name)),
            };

            foreach (var type in module.GetTypes())
            {
                DescribeType(type, result);
            }

            return result;
        }

        private void DescribeType(TypeDefinition type, Dictionary<string, SortedDictionary<string, string>> result)
        {
            Add(result, "T:" + type.FullName, new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["attributes"] = type.Attributes.ToString(),
                ["base"] = type.BaseType is null ? "-" : Type(type.BaseType),
                ["interfaces"] = string.Join("; ", type.Interfaces.Select(i => Type(i.InterfaceType) + Attributes(i))),
                ["generic"] = Generic(type),
                ["layout"] = $"{type.PackingSize} {type.ClassSize}",
                ["custom"] = Attributes(type),
                ["security"] = Security(type),
                ["order"] = string.Join("; ", type.Fields.Select(f => f.Name)) + " | " + string.Join("; ", type.Methods.Select(m => m.FullName)) +
                    " | " + string.Join("; ", type.Properties.Select(p => p.Name)) + " | " + string.Join("; ", type.Events.Select(e => e.Name)),
            });

            foreach (var field in type.Fields)
            {
                Add(result, "F:" + field.FullName, new SortedDictionary<string, string>(StringComparer.Ordinal)
                {
                    ["attributes"] = field.Attributes.ToString(),
                    ["type"] = Type(field.FieldType),
                    ["constant"] = field.HasConstant ? Value(field.Constant) : "-",
                    ["initial"] = field.InitialValue is { Length: > 0 } initial ? Convert.ToHexString(initial) : "-",
                    ["offset"] = field.Offset.ToString(CultureInfo.InvariantCulture),
                    ["marshal"] = field.MarshalInfo?.NativeType.ToString() ?? "-",
                    ["custom"] = Attributes(field),
                });
            }

            foreach (var method in type.Methods)
            {
                var body = string.Empty;
                if (method.HasBody)
                {
                    var lines = IlAssert.DumpFull(method).Split('\n').Select(Scoped);
                    body = string.Join('\n', lines) + $"initlocals {method.Body.InitLocals} maxstack {method.Body.MaxStackSize.ToString(CultureInfo.InvariantCulture)}";
                }

                Add(result, "M:" + method.FullName, new SortedDictionary<string, string>(StringComparer.Ordinal)
                {
                    ["attributes"] = method.Attributes + " impl " + method.ImplAttributes + " sem " + method.SemanticsAttributes,
                    ["callingconvention"] = $"{method.CallingConvention} hasthis {method.HasThis} explicitthis {method.ExplicitThis}",
                    ["return"] = Type(method.ReturnType) + Attributes(method.MethodReturnType) + (method.MethodReturnType.HasConstant ? " = " + Value(method.MethodReturnType.Constant) : string.Empty),
                    ["parameters"] = string.Join("; ", method.Parameters.Select(p =>
                        $"{p.Name} {p.Attributes} {Type(p.ParameterType)}{(p.HasConstant ? " = " + Value(p.Constant) : string.Empty)}{Attributes(p)}")),
                    ["generic"] = Generic(method),
                    ["overrides"] = string.Join("; ", method.Overrides.Select(o => o.FullName + " @" + Scope(o.DeclaringType))),
                    ["pinvoke"] = method.PInvokeInfo is { } pinvoke ? $"{pinvoke.Module?.Name} {pinvoke.EntryPoint} {pinvoke.Attributes}" : "-",
                    ["security"] = Security(method),
                    ["custom"] = Attributes(method),
                    ["body"] = body,
                });
            }

            foreach (var property in type.Properties)
            {
                Add(result, "P:" + property.FullName, new SortedDictionary<string, string>(StringComparer.Ordinal)
                {
                    ["attributes"] = property.Attributes.ToString() + " hasthis " + property.HasThis,
                    ["type"] = Type(property.PropertyType),
                    ["accessors"] = $"get {property.GetMethod?.FullName ?? "-"} set {property.SetMethod?.FullName ?? "-"} other {string.Join(",", property.OtherMethods.Select(m => m.FullName))}",
                    ["constant"] = property.HasConstant ? Value(property.Constant) : "-",
                    ["custom"] = Attributes(property),
                });
            }

            foreach (var @event in type.Events)
            {
                Add(result, "E:" + @event.FullName, new SortedDictionary<string, string>(StringComparer.Ordinal)
                {
                    ["attributes"] = @event.Attributes.ToString(),
                    ["type"] = Type(@event.EventType),
                    ["accessors"] = $"add {@event.AddMethod?.FullName ?? "-"} remove {@event.RemoveMethod?.FullName ?? "-"} invoke {@event.InvokeMethod?.FullName ?? "-"}",
                    ["custom"] = Attributes(@event),
                });
            }
        }

        /// <summary>
        /// Adds a member under its key. A key already taken (two methods of one type with the same full name: valid metadata, as in Rust's
        /// <c>GamePhysics</c>) gets <c> #2</c>, <c> #3</c> ... in declaration order, so every member is compared and none overwrites another.
        /// </summary>
        private static void Add(Dictionary<string, SortedDictionary<string, string>> result, string key, SortedDictionary<string, string> aspects)
        {
            var unique = key;
            for (var n = 2; !result.TryAdd(unique, aspects); n++)
            {
                unique = key + " #" + n.ToString(CultureInfo.InvariantCulture);
            }
        }

        /// <summary>
        /// A body dump line with the own-assembly reference scope spelled as the module, counting each rewrite.
        /// </summary>
        private string Scoped(string line)
        {
            var scoped = LegacyComparison.SelfReferenceScope(line, _self, _module);
            if (!ReferenceEquals(scoped, line) && scoped != line)
            {
                SelfScopes++;
            }

            return scoped;
        }

        private string Type(TypeReference type) => type.FullName + " @" + Scope(type);

        private string Scope(TypeReference type)
        {
            var element = type.GetElementType();
            if (element is GenericParameter)
            {
                return "!";
            }

            var scope = element.Scope;
            if (scope is AssemblyNameReference reference && reference.Name == _self)
            {
                SelfScopes++;

                return _module;
            }

            // Generic instances: the arguments' scopes matter as much as the element's.
            var name = scope?.Name ?? "?";

            return type is GenericInstanceType instance ? name + "<" + string.Join(",", instance.GenericArguments.Select(Scope)) + ">" : name;
        }

        private string Generic(IGenericParameterProvider provider) =>
            string.Join("; ", provider.GenericParameters.Select(g => $"{g.Name} {g.Attributes} : {string.Join(",", g.Constraints.Select(c => Type(c.ConstraintType)))}{Attributes(g)}"));

        private string Attributes(ICustomAttributeProvider provider) =>
            provider.HasCustomAttributes
                ? " [" + string.Join("; ", provider.CustomAttributes.Select(a => a.Constructor.FullName + " @" + Scope(a.Constructor.DeclaringType) + " " + Convert.ToHexString(a.GetBlob()))) + "]"
                : string.Empty;

        private static string Security(ISecurityDeclarationProvider provider) =>
            string.Join("; ", provider.SecurityDeclarations.Select(s => s.Action + " " + Convert.ToHexString(s.GetBlob())));

        private static string Resource(Resource resource) => resource switch
        {
            EmbeddedResource embedded => $"{embedded.Name} {embedded.Attributes} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(embedded.GetResourceData()))}",
            LinkedResource linked => $"{linked.Name} {linked.Attributes} file {linked.File}",
            AssemblyLinkedResource linked => $"{linked.Name} {linked.Attributes} assembly {linked.Assembly.FullName}",
            _ => resource.Name,
        };

        private static string Value(object? value) => value switch
        {
            null => "null",
            string s => "\"" + s + "\"",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture) + ":" + value.GetType().Name,
            _ => value.ToString() ?? string.Empty,
        };
    }

    /// <summary>
    /// A short multi-line summary of a comparison for test output.
    /// </summary>
    /// <param name="name">The assembly.</param>
    /// <param name="comparison">The comparison.</param>
    /// <returns>The text.</returns>
    public static string Summary(string name, AssemblyComparison comparison)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{name}: {comparison.Diffs.Length} differences; compared ");
        text.Append(string.Join(", ", comparison.Members.OrderBy(m => m.Key).Select(m => $"{m.Key} {m.Value.ToString(CultureInfo.InvariantCulture)}")));
        text.Append(CultureInfo.InvariantCulture, $", bodies {comparison.MethodBodies}; self scopes normalised legacy {comparison.LegacySelfScopes} new {comparison.NewSelfScopes}");
        text.Append("; explained: ").Append(comparison.Explained.IsEmpty ? "none" : string.Join(", ", comparison.Explained.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key} {e.Value.ToString(CultureInfo.InvariantCulture)}")));

        return text.ToString();
    }
}
