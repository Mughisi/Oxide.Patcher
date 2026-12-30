using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.V2;

namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// Writes a <see cref="ResolvedProject"/> as a legacy <c>.opj</c> (v1) file, the shape the old Oxide patcher reads and the inverse of
/// <see cref="LegacyOpjReader"/>. It is laid out as the legacy tool wrote it (LF line endings, no byte order mark, no final line ending), so an unchanged
/// project comes back out byte for byte.
/// <list type="bullet">
/// <item>Manifests are in layer order. Hooks are in the order an author lists them, or in the order the project applies them where the listing would be applied
/// differently (see <see cref="OpjV1Arrangement"/>).</item>
/// <item>Hook ids, orders, context fingerprints, layers and the Oxide.Core path are not written.</item>
/// <item>A hook that v1 cannot express is left out with everything that depends on it and reported (see <see cref="OpjV1Omissions"/>). The finished file
/// is checked against the project (<see cref="OpjV1SelfCheck"/>). Nothing is thrown for the project's content.</item>
/// </list>
/// </summary>
public static class OpjV1Writer
{
    private const string _dateFormat = "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF";

    private static readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Writes <paramref name="project"/> as legacy v1 <c>.opj</c> text and drops the warnings about hooks that were left out; see <see cref="WriteWithDiagnostics"/> to get them.
    /// </summary>
    /// <param name="project">The merged project.</param>
    /// <returns>The file contents.</returns>
    public static byte[] Write(ResolvedProject project) => WriteWithDiagnostics(project).Content;

    /// <summary>
    /// Writes <paramref name="project"/> as legacy v1 <c>.opj</c> text.
    /// </summary>
    /// <param name="project">The merged project.</param>
    /// <returns>The file contents, a warning for every hook that was left out, and an information for every clone written without its link.</returns>
    public static OpjV1WriteResult WriteWithDiagnostics(ResolvedProject project)
    {
        ArgumentNullException.ThrowIfNull(project);

        var order = Positions.Of(project.Project);
        var refused = new Dictionary<HookDefinition, string>(ReferenceEqualityComparer.Instance);
        while (true)
        {
            var plans = OpjV2Writer.Items(project.Manifests).OrderBy(m => order.ManifestRank(m.AssemblyName)).Select(m => Plan.Of(m, order, refused)).ToList();
            var content = Render(project.Project, plans, order);

            // Every hook found is in the file now and not in the next one, so this ends.
            var wrong = OpjV1SelfCheck.Differences(content, [.. plans.Select(static p => (p.Manifest.AssemblyName, p.Arrangement))]);
            if (wrong.Count == 0)
            {
                return new OpjV1WriteResult(content, [.. plans.SelectMany(static p => p.Diagnostics())]);
            }

            foreach (var (hook, reason) in wrong)
            {
                refused.Add(hook, reason);
            }
        }
    }

    private static byte[] Render(Project source, List<Plan> plans, Positions order)
    {
        var json = new JsonText();
        json.BeginObject();
        json.Property("Name", source.Name);
        json.Property("TargetDirectory", source.TargetDirectory);
        json.BeginArray("Manifests");
        foreach (var plan in plans)
        {
            WriteManifest(json, plan, order);
        }

        json.EndArray();
        json.EndObject();

        return _utf8.GetBytes(json.ToString());
    }

    /// <summary>
    /// What is written of the hooks of one assembly.
    /// </summary>
    private sealed record Plan(ResolvedManifest Manifest, HookDefinition[] Listed, IReadOnlyDictionary<HookDefinition, string> Omitted, OpjV1Arrangement Arrangement)
    {
        public static Plan Of(ResolvedManifest manifest, Positions order, Dictionary<HookDefinition, string> refused)
        {
            var listed = Positions.InListOrder(OpjV2Writer.Items(manifest.Hooks));
            var merged = OpjV2Writer.Items(manifest.Hooks).Select(static h => h.Hook).ToList();
            var omitted = OpjV1Omissions.Of(merged, Inexpressible, refused);

            return new Plan(manifest, listed, omitted, OpjV1Arrangement.Of(listed, merged, omitted));
        }

        public IEnumerable<Diagnostic> Diagnostics()
        {
            var unlinked = Arrangement.Entries.Where(static e => e.Unlinked).Select(static e => e.Source).ToHashSet<HookDefinition>(ReferenceEqualityComparer.Instance);
            foreach (var hook in Listed)
            {
                if (Omitted.TryGetValue(hook, out var reason))
                {
                    yield return new Diagnostic(
                        DiagnosticCodes.LegacyExportHookSkipped,
                        Severity.Warning,
                        $"Hook '{hook.Name}' is not in the exported legacy file: {reason}.",
                        hook.Id,
                        Manifest.AssemblyName);
                }
                else if (unlinked.Contains(hook))
                {
                    yield return new Diagnostic(
                        DiagnosticCodes.LegacyExportCloneUnlinked,
                        Severity.Info,
                        $"Hook '{hook.Name}' is in the exported legacy file without its link to its base hook '{hook.BaseHookName}', which the old patcher could not follow; both are applied where the project applies them.",
                        hook.Id,
                        Manifest.AssemblyName);
                }
            }
        }
    }

    private static void WriteManifest(JsonText json, Plan plan, Positions order)
    {
        var manifest = plan.Manifest;
        json.BeginObject();
        json.Property("AssemblyName", manifest.AssemblyName);
        json.BeginArray("Hooks");
        foreach (var entry in plan.Arrangement.Entries)
        {
            WriteHook(json, entry.Written, manifest.AssemblyName);
        }

        json.EndArray();

        json.BeginArray("Modifiers");
        foreach (var modifier in OpjV2Writer.Items(manifest.Modifiers).OrderBy(m => order.ModifierRank(m)))
        {
            WriteModifier(json, modifier);
        }

        json.EndArray();

        json.BeginArray("Fields");
        foreach (var field in OpjV2Writer.Items(manifest.Fields).OrderBy(f => order.FieldRank(f)))
        {
            WriteField(json, field);
        }

        json.EndArray();
        json.EndObject();
    }

    /// <summary>
    /// Why the format has no words for a hook; null when it has. Where an index ends up is for <see cref="OpjV1Omissions"/>.
    /// </summary>
    private static string? Inexpressible(HookDefinition hook)
    {
        switch (hook)
        {
            case SimpleHook simple:
                return simple.ReturnBehavior == ReturnBehavior.ModifyRefArg
                    ? "its return behavior ModifyRefArg is retired"
                    : null;
            case ModifyHook modify:
                var instructions = OpjV2Writer.Items(modify.Instructions);
                for (var i = 0; i < instructions.Length; i++)
                {
                    if (!TryOperand(instructions[i].Operand, out _))
                    {
                        return $"instruction {(i + 1).ToString(CultureInfo.InvariantCulture)} ('{instructions[i].OpCode}') has an operand of type {instructions[i].Operand!.GetType().Name}, "
                            + "but the legacy format only has no operand, text and whole numbers";
                    }
                }

                return null;
            case InitOxideHook:
                return null;
            case CSharpHook:
                return "the legacy format cannot hold C# source";
            default:
                return $"the legacy format has no hook kind for {hook.GetType().Name}";
        }
    }

    private static void WriteHook(JsonText json, HookDefinition hook, string assembly)
    {
        json.BeginObject();
        json.Property("Type", hook switch { SimpleHook => "Simple", ModifyHook => "Modify", _ => "InitOxide" });
        json.BeginObject("Hook");

        // Newtonsoft writes the properties of the most derived class first.
        switch (hook)
        {
            case SimpleHook simple:
                json.Property("InjectionIndex", simple.InjectionIndex);
                json.Property("ReturnBehavior", (int)simple.ReturnBehavior);
                json.Property("ArgumentBehavior", (int)simple.ArgumentBehavior);
                json.Property("ArgumentString", simple.ArgumentString);
                if (simple.Deprecation is { } deprecation)
                {
                    json.BeginObject("Deprecation");
                    json.Property("ReplacementHook", deprecation.ReplacementHook);
                    json.Property("RemovalDate", FormatDate(deprecation.RemovalDate));
                    json.EndObject();
                }

                break;
            case ModifyHook modify:
                json.Property("InjectionIndex", modify.InjectionIndex);
                json.Property("RemoveCount", modify.RemoveCount);
                json.BeginArray("Instructions");
                foreach (var instruction in OpjV2Writer.Items(modify.Instructions))
                {
                    WriteInstruction(json, instruction);
                }

                json.EndArray();
                json.Property("ArgumentOverride", modify.ArgumentOverride);
                break;
            case InitOxideHook init:
                json.Property("InjectionIndex", init.InjectionIndex);
                break;
        }

        json.Property("HookTypeName", hook switch { SimpleHook => "Simple", ModifyHook => "Modify", _ => "Initialize Oxide" });
        json.Property("Name", hook.Name);
        json.Property("HookName", hook.HookName);
        json.Property("HookDescription", hook.Description);

        // The layers may spell the name in different cases; the old patcher compares it with that of the manifest as it is.
        json.Property("AssemblyName", string.Equals(hook.AssemblyName, assembly, StringComparison.OrdinalIgnoreCase) ? assembly : hook.AssemblyName);
        json.Property("TypeName", hook.TypeName);
        json.Property("Flagged", hook.Flagged);
        json.Property("FlagReason", hook.FlagReason);
        json.BeginObject("Signature");
        json.Property("Exposure", (int)hook.Signature.Exposure);
        json.Property("Name", hook.Signature.Name);
        json.Property("ReturnType", hook.Signature.ReturnType);
        json.StringArray("Parameters", OpjV2Writer.Items(hook.Signature.Parameters));
        json.EndObject();
        json.Property("MSILHash", hook.MsilHash);
        json.Property("BaseHookName", hook.BaseHookName);
        json.Property("HookCategory", hook.Category);
        json.EndObject();
        json.EndObject();
    }

    private static void WriteInstruction(JsonText json, InstructionData instruction)
    {
        json.BeginObject();
        json.Property("OpCode", instruction.OpCode);
        json.Property("OpType", instruction.OpType.ToString());
        TryOperand(instruction.Operand, out var operand);
        switch (operand)
        {
            case string text:
                json.Property("Operand", text);
                break;
            case long number:
                json.Property("Operand", number);
                break;
        }

        if (instruction.ReferencesNewInstruction)
        {
            json.Property("ReferencesNewInstruction", true);
        }

        json.EndObject();
    }

    /// <summary>
    /// Null, a string or an integer of any width (as <see cref="long"/>); anything else is not a v1 operand.
    /// </summary>
    internal static bool TryOperand(object? operand, out object? normalised)
    {
        switch (operand)
        {
            case null:
            case string:
            case long:
                normalised = operand;

                return true;
            case sbyte or byte or short or ushort or int or uint:
                normalised = Convert.ToInt64(operand, CultureInfo.InvariantCulture);

                return true;
            case ulong number when number <= long.MaxValue:
                normalised = (long)number;

                return true;
            default:
                normalised = null;

                return false;
        }
    }

    /// <summary>
    /// ISO 8601 without a zone designator and with the shortest exact fraction, like Newtonsoft wrote a date of unspecified kind; a local time is converted to UTC first.
    /// </summary>
    internal static string FormatDate(DateTime value) =>
        (value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value).ToString(_dateFormat, CultureInfo.InvariantCulture);

    private static void WriteModifier(JsonText json, ModifierDefinition modifier)
    {
        json.BeginObject();
        json.Property("Name", modifier.Name);
        json.Property("AssemblyName", modifier.AssemblyName);
        json.Property("TypeName", modifier.TypeName);
        json.Property("Type", (int)modifier.Type);
        json.IntArray("TargetExposure", OpjV2Writer.Items(modifier.TargetExposure).Select(static e => (int)e));
        json.Property("Flagged", modifier.Flagged);
        json.Property("FlagReason", modifier.FlagReason);
        json.BeginObject("Signature");
        json.IntArray("Exposure", OpjV2Writer.Items(modifier.Signature.Exposure).Select(static e => (int)e));
        json.Property("Name", modifier.Signature.Name);
        json.Property("FullTypeName", modifier.Signature.FullTypeName);
        json.StringArray("Parameters", OpjV2Writer.Items(modifier.Signature.Parameters));
        json.EndObject();
        json.Property("MSILHash", modifier.MsilHash);
        json.EndObject();
    }

    private static void WriteField(JsonText json, NewField field)
    {
        json.BeginObject();
        json.Property("Name", field.Name);
        json.Property("AssemblyName", field.AssemblyName);
        json.Property("TypeName", field.TypeName);
        json.Property("FieldType", field.FieldType);
        json.Property("Flagged", field.Flagged);
        json.Property("FlagReason", field.FlagReason);
        json.EndObject();
    }

    /// <summary>
    /// Where manifests, modifiers and fields stood in the layers, so that the file keeps the listed order rather than the merge's sorted order.
    /// Anything unknown ranks last, and every sort is stable, so the merged order decides ties.
    /// </summary>
    private sealed class Positions
    {
        private readonly Dictionary<string, int> _manifests = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string, string, string), int> _modifierGroups = [];
        private readonly Dictionary<ModifierDefinition, int> _modifiers = [];
        private readonly Dictionary<(string, string, string), int> _fieldGroups = [];
        private readonly Dictionary<NewField, int> _fields = [];

        public static Positions Of(Project project)
        {
            var positions = new Positions();
            var modifierIndex = 0;
            var fieldIndex = 0;
            foreach (var layer in OpjV2Writer.Items(project.Layers))
            {
                foreach (var manifest in OpjV2Writer.Items(layer.Manifests))
                {
                    positions._manifests.TryAdd(manifest.AssemblyName, positions._manifests.Count);
                    foreach (var modifier in OpjV2Writer.Items(manifest.Modifiers))
                    {
                        positions._modifierGroups.TryAdd(Key(modifier.AssemblyName, modifier.TypeName, modifier.Name), modifierIndex);
                        positions._modifiers[modifier] = modifierIndex++;
                    }

                    foreach (var field in OpjV2Writer.Items(manifest.Fields))
                    {
                        positions._fieldGroups.TryAdd(Key(field.AssemblyName, field.TypeName, field.Name), fieldIndex);
                        positions._fields[field] = fieldIndex++;
                    }
                }
            }

            return positions;
        }

        /// <summary>
        /// The hooks in the order an author lists them: by layer, then by <see cref="HookDefinition.Order"/>, then by id. A base hook stays where it was
        /// written; the legacy engine moves it to its last clone when it reads the file.
        /// </summary>
        public static HookDefinition[] InListOrder(ImmutableArray<ResolvedHook> hooks) =>
            [.. hooks
                .OrderBy(static h => h.LayerIndex)
                .ThenBy(static h => h.Hook.Order)
                .ThenBy(static h => h.Hook.Id.Value, StringComparer.Ordinal)
                .Select(static h => h.Hook)];

        public int ManifestRank(string assembly) => _manifests.TryGetValue(assembly, out var rank) ? rank : int.MaxValue;

        public (int Group, int Item) ModifierRank(ModifierDefinition modifier) =>
            (_modifierGroups.GetValueOrDefault(Key(modifier.AssemblyName, modifier.TypeName, modifier.Name), int.MaxValue), _modifiers.GetValueOrDefault(modifier, int.MaxValue));

        public (int Group, int Item) FieldRank(NewField field) =>
            (_fieldGroups.GetValueOrDefault(Key(field.AssemblyName, field.TypeName, field.Name), int.MaxValue), _fields.GetValueOrDefault(field, int.MaxValue));

        private static (string, string, string) Key(string assembly, string type, string name) =>
            (assembly.ToUpperInvariant(), type, name);
    }

    /// <summary>
    /// A JSON text writer that lays out like Newtonsoft's <c>Formatting.Indented</c> (two spaces, <c>"name": value</c>, empty arrays as <c>[]</c>)
    /// and escapes strings like its default <c>StringEscapeHandling</c>: the quote, the backslash and the control characters, plus U+0085,
    /// U+2028 and U+2029; everything else, non-ASCII included, is written as it is.
    /// </summary>
    private sealed class JsonText
    {
        private readonly StringBuilder _text = new();
        private readonly Stack<bool> _hasItems = new();
        private bool _afterName;

        public override string ToString() => _text.ToString();

        public void BeginObject(string? name = null) => Begin('{', name);

        public void EndObject() => End('}');

        public void BeginArray(string name) => Begin('[', name);

        public void EndArray() => End(']');

        public void Property(string name, string? value)
        {
            if (value is not null)
            {
                Name(name);
                Quote(value);
                _afterName = false;
            }
        }

        public void Property(string name, long value)
        {
            Name(name);
            _text.Append(value.ToString(CultureInfo.InvariantCulture));
            _afterName = false;
        }

        public void Property(string name, bool value)
        {
            Name(name);
            _text.Append(value ? "true" : "false");
            _afterName = false;
        }

        public void StringArray(string name, ImmutableArray<string> values)
        {
            BeginArray(name);
            foreach (var value in values)
            {
                Separator();
                Quote(value);
            }

            EndArray();
        }

        public void IntArray(string name, IEnumerable<int> values)
        {
            BeginArray(name);
            foreach (var value in values)
            {
                Separator();
                _text.Append(value.ToString(CultureInfo.InvariantCulture));
            }

            EndArray();
        }

        private void Begin(char open, string? name)
        {
            if (name is not null)
            {
                Name(name);
            }

            if (_afterName)
            {
                _afterName = false;
            }
            else
            {
                Separator();
            }

            _text.Append(open);
            _hasItems.Push(false);
        }

        private void End(char close)
        {
            if (_hasItems.Pop())
            {
                NewLine();
            }

            _text.Append(close);
        }

        private void Name(string name)
        {
            Separator();
            Quote(name);
            _text.Append(": ");
            _afterName = true;
        }

        /// <summary>
        /// Starts the next item of the open container: a comma after the previous one, then a line break and the indentation.
        /// </summary>
        private void Separator()
        {
            if (_hasItems.Count == 0)
            {
                return;
            }

            if (_hasItems.Pop())
            {
                _text.Append(',');
            }

            _hasItems.Push(true);
            NewLine();
        }

        private void NewLine() => _text.Append('\n').Append(' ', _hasItems.Count * 2);

        private void Quote(string value)
        {
            _text.Append('"');
            foreach (var c in value)
            {
                switch (c)
                {
                    case '"':
                        _text.Append("\\\"");
                        break;
                    case '\\':
                        _text.Append("\\\\");
                        break;
                    case '\b':
                        _text.Append("\\b");
                        break;
                    case '\f':
                        _text.Append("\\f");
                        break;
                    case '\n':
                        _text.Append("\\n");
                        break;
                    case '\r':
                        _text.Append("\\r");
                        break;
                    case '\t':
                        _text.Append("\\t");
                        break;
                    case < ' ' or '\u0085' or '\u2028' or '\u2029':
                        _text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        break;
                    default:
                        _text.Append(c);
                        break;
                }
            }

            _text.Append('"');
        }
    }
}
