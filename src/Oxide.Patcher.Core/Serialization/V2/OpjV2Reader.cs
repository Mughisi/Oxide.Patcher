using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Legacy;

namespace Oxide.Patcher.Serialization.V2;

/// <summary>
/// Reads <c>.opj</c> v2 text (see <see cref="OpjV2Writer"/>) into a <see cref="Layer"/>. The reader never throws for bad
/// input: a damaged hook, modifier or field is reported as a <see cref="Diagnostic"/> with the line and column of the
/// problem and skipped while everything else still loads. It is tolerant about key order, unknown keys, comments,
/// trailing commas, a byte order mark and CRLF line endings. Enumerations are read from their names or numbers.
/// </summary>
public static class OpjV2Reader
{
    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// Reads a v2 layer file.
    /// </summary>
    /// <param name="utf8Json">The file contents; a leading UTF-8 byte order mark is ignored.</param>
    /// <returns>The layer (null when the file is not JSON, not a v2 layer file or has an unsupported schema version) and the diagnostics.</returns>
    public static (Layer? Layer, ImmutableArray<Diagnostic> Diagnostics) Read(ReadOnlyMemory<byte> utf8Json)
    {
        var span = utf8Json.Span;
        if (span.StartsWith(Utf8Bom))
        {
            span = span[Utf8Bom.Length..];
        }

        var diagnostics = new List<Diagnostic>();
        try
        {
            var lines = new LegacyLineMap(span);
            var root = LegacyJsonParser.Parse(span, lines, out var error);
            if (root is null)
            {
                diagnostics.Add(new Diagnostic(
                    DiagnosticCodes.MalformedJson,
                    Severity.Error,
                    $"The layer file is not valid JSON: {error.Message}",
                    Line: error.Line,
                    Column: error.Column));

                return (null, [.. diagnostics]);
            }

            var layer = new Importer(lines, diagnostics).ReadFile(root);

            return (layer, [.. diagnostics]);
        }
#pragma warning disable CA1031 // The reader boundary: no input may crash the caller; the failure is returned as a diagnostic.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            diagnostics.Add(new Diagnostic(
                DiagnosticCodes.InvalidProjectFile,
                Severity.Error,
                $"Unexpected failure while reading the layer file: {ex.Message}"));

            return (null, [.. diagnostics]);
        }
#pragma warning restore CA1031
    }

    private sealed class Importer(LegacyLineMap lines, List<Diagnostic> diagnostics) : OpjTreeImporter(lines, diagnostics)
    {
        public Layer? ReadFile(LegacyJsonValue root)
        {
            if (root.Kind != LegacyJsonKind.Object)
            {
                Report(DiagnosticCodes.InvalidProjectFile, Severity.Error, "The layer file must contain a JSON object.", root);

                return null;
            }

            var schemaNode = root.Find("schema");
            if (schemaNode is null)
            {
                Report(DiagnosticCodes.InvalidProjectFile, Severity.Error, "The layer file has no 'schema' version.", root);

                return null;
            }

            if (schemaNode.Kind != LegacyJsonKind.Number
                || !int.TryParse(schemaNode.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var schema))
            {
                Report(DiagnosticCodes.InvalidProjectFile, Severity.Error, "'schema' must be an integer.", schemaNode);

                return null;
            }

            if (schema != OpjSchema.CurrentLayerSchema)
            {
                Report(
                    DiagnosticCodes.UnsupportedSchema,
                    Severity.Error,
                    schema > OpjSchema.CurrentLayerSchema
                        ? $"The layer file uses schema version {schema.ToString(CultureInfo.InvariantCulture)}, which is newer than this tool understands (it reads version {OpjSchema.CurrentLayerSchema.ToString(CultureInfo.InvariantCulture)}); update the tool."
                        : $"The layer file uses schema version {schema.ToString(CultureInfo.InvariantCulture)}, which is not a known layer file version.",
                    schemaNode);

                return null;
            }

            var layerNode = root.Find("layer");
            if (layerNode is not { Kind: LegacyJsonKind.Object })
            {
                Report(DiagnosticCodes.InvalidProjectFile, Severity.Error, "The layer file has no 'layer' object.", layerNode ?? root);

                return null;
            }

            var scope = new ImportScope(DiagnosticCodes.InvalidProjectFile, "layer", null);
            var name = RequiredString(scope, layerNode, "name");
            var role = OptionalEnum<LayerRole>(scope, layerNode, "role");
            var readOnly = OptionalBool(scope, layerNode, "readOnly");
            var targetBuild = OptionalString(scope, layerNode, "targetBuild");
            if (scope.Failed || name is null)
            {
                return null;
            }

            var manifests = ImmutableArray.CreateBuilder<Manifest>();
            var manifestsNode = root.Find("manifests");
            if (manifestsNode is { IsNull: false })
            {
                if (manifestsNode.Kind != LegacyJsonKind.Array)
                {
                    Report(DiagnosticCodes.InvalidProjectFile, Severity.Error, "'manifests' must be an array.", manifestsNode);
                }
                else
                {
                    foreach (var item in manifestsNode.Items)
                    {
                        if (ReadManifest(item) is { } manifest)
                        {
                            manifests.Add(manifest);
                        }
                    }
                }
            }

            return new Layer(name, role, readOnly, targetBuild, manifests.ToImmutable());
        }

        private Manifest? ReadManifest(LegacyJsonValue node)
        {
            if (node.Kind != LegacyJsonKind.Object)
            {
                Report(DiagnosticCodes.InvalidManifest, Severity.Error, "A manifest entry must be a JSON object; it is skipped.", node);

                return null;
            }

            var scope = new ImportScope(DiagnosticCodes.InvalidManifest, "manifest", null);
            var assembly = RequiredString(scope, node, "assemblyName");
            if (assembly is null)
            {
                return null;
            }

            return new Manifest(
                assembly,
                ReadHooks(node.Find("hooks"), assembly),
                ReadModifiers(node.Find("modifiers"), assembly),
                ReadFields(node.Find("fields"), assembly));
        }

        private ImmutableArray<HookDefinition> ReadHooks(LegacyJsonValue? node, string manifestAssembly)
        {
            if (node is null || node.IsNull)
            {
                return [];
            }

            if (node.Kind != LegacyJsonKind.Array)
            {
                Report(DiagnosticCodes.InvalidManifest, Severity.Error, $"'hooks' of '{manifestAssembly}' must be an array.", node, assembly: manifestAssembly);

                return [];
            }

            var hooks = ImmutableArray.CreateBuilder<HookDefinition>(node.Items.Count);
            var baseNodes = new List<LegacyJsonValue?>();
            var ids = new HashSet<HookId>();
            var nameKeys = new HashSet<(string Assembly, string Name)>();
            for (var position = 0; position < node.Items.Count; position++)
            {
                var item = node.Items[position];
                if (ReadHook(item, manifestAssembly, position) is not { } hook)
                {
                    continue;
                }

                // Hooks are keyed by id and by (assembly, name), both of which must be unique. A stored id cannot be
                // changed, so a later duplicate is skipped.
                if (!ids.Add(hook.Id))
                {
                    Report(
                        DiagnosticCodes.DuplicateHookId,
                        Severity.Error,
                        $"Hook '{hook.Name}' in '{manifestAssembly}' has the id '{hook.Id.Value}', which an earlier hook already has; it is skipped.",
                        item.Find("id") ?? item,
                        hook.Id,
                        manifestAssembly);
                    continue;
                }

                if (!nameKeys.Add((hook.AssemblyName, hook.Name)))
                {
                    Report(
                        DiagnosticCodes.DuplicateHookName,
                        Severity.Error,
                        $"The hook name '{hook.Name}' is used more than once for '{hook.AssemblyName}'; the later hook is skipped.",
                        item.Find("name") ?? item,
                        hook.Id,
                        manifestAssembly);
                    ids.Remove(hook.Id);
                    continue;
                }

                hooks.Add(hook);
                baseNodes.Add(item.Find("baseHookName"));
            }

            var names = new HashSet<string>(hooks.Select(static h => h.Name), StringComparer.Ordinal);
            for (var i = 0; i < hooks.Count; i++)
            {
                if (hooks[i].BaseHookName is { } baseName && !names.Contains(baseName))
                {
                    Report(
                        DiagnosticCodes.MissingBaseHook,
                        Severity.Warning,
                        $"Could not find base hook '{baseName}' for hook '{hooks[i].Name}' in '{manifestAssembly}'.",
                        baseNodes[i] ?? node,
                        hooks[i].Id,
                        manifestAssembly);
                }
            }

            return hooks.ToImmutable();
        }

        private HookDefinition? ReadHook(LegacyJsonValue item, string manifestAssembly, int position)
        {
            var label = $"#{position.ToString(CultureInfo.InvariantCulture)}";
            if (item.Kind != LegacyJsonKind.Object)
            {
                Report(DiagnosticCodes.InvalidHook, Severity.Error, $"Hook {label} of '{manifestAssembly}' must be a JSON object; it is skipped.", item, assembly: manifestAssembly);

                return null;
            }

            if (item.Find("name") is { Kind: LegacyJsonKind.String, Text: { Length: > 0 } shownName })
            {
                label = $"'{shownName}'";
            }

            var scope = new ImportScope(DiagnosticCodes.InvalidHook, $"hook {label}", manifestAssembly);
            var typeNode = item.Find("type");
            var kindName = typeNode is { Kind: LegacyJsonKind.String } ? typeNode.Text : null;
            var kind = kindName is null ? null : OpjSchema.HookKindType(kindName);
            if (kind is null)
            {
                Report(
                    DiagnosticCodes.InvalidHook,
                    Severity.Error,
                    kindName is null
                        ? $"Could not read the type of {scope.Subject}; it is skipped."
                        : $"Unknown type '{kindName}' for {scope.Subject}; it is skipped.",
                    typeNode ?? item,
                    assembly: manifestAssembly);

                return null;
            }

            // Identity first, so that later problems can name the hook by its id.
            var name = RequiredString(scope, item, "name");
            var assembly = OptionalString(scope, item, "assemblyName") ?? manifestAssembly;
            var type = RequiredString(scope, item, "typeName");
            var signature = ReadSignature(scope, item);
            if (name is null || type is null || signature is null)
            {
                return null;
            }

            var storedId = OptionalString(scope, item, "id");
            var id = new HookId(string.IsNullOrEmpty(storedId) ? HookId.From(assembly, type, signature, name).Value : storedId);
            scope.Hook = id;

            var hookName = OptionalString(scope, item, "hookName") ?? name;
            var description = ReadText(scope, item, "description");
            var category = OptionalString(scope, item, "category");
            var msilHash = OptionalString(scope, item, "msilHash") ?? string.Empty;
            var flagged = OptionalBool(scope, item, "flagged");
            var flagReason = ReadText(scope, item, "flagReason");
            var baseName = OptionalString(scope, item, "baseHookName");
            if (string.IsNullOrEmpty(baseName))
            {
                baseName = null;
            }

            var order = item.Find("order") is { IsNull: false } ? OptionalInt(scope, item, "order") : position;
            var fingerprint = OptionalString(scope, item, "contextFingerprint");
            var disabled = OptionalBool(scope, item, "disabled");
            var injectionIndex = RequiredInt(scope, item, "injectionIndex");
            var indexBase = OptionalEnum<IndexBase>(scope, item, "indexBase");

            HookDefinition? hook = null;
            if (kind == typeof(SimpleHook))
            {
                var returnBehavior = OptionalEnum<ReturnBehavior>(scope, item, "returnBehavior");
                var argumentBehavior = OptionalEnum<ArgumentBehavior>(scope, item, "argumentBehavior");
                var argumentString = OptionalString(scope, item, "argumentString");
                var deprecation = ReadDeprecation(scope, item);

                if (!scope.Failed && returnBehavior == ReturnBehavior.ModifyRefArg)
                {
                    Report(
                        DiagnosticCodes.RetiredReturnBehavior,
                        Severity.Warning,
                        $"Retired return behavior 'ModifyRefArg' in {scope.Subject}; the hook is skipped.",
                        item.Find("returnBehavior") ?? item,
                        scope.Hook,
                        manifestAssembly);

                    return null;
                }

                hook = new SimpleHook(id, name, hookName, description, category, assembly, type, signature, msilHash, flagged, flagReason, baseName, order, fingerprint, disabled)
                {
                    InjectionIndex = injectionIndex,
                    IndexBase = indexBase,
                    ReturnBehavior = returnBehavior,
                    ArgumentBehavior = argumentBehavior,
                    ArgumentString = argumentString,
                    Deprecation = deprecation
                };
            }
            else if (kind == typeof(ModifyHook))
            {
                var removeCount = OptionalInt(scope, item, "removeCount");
                var argumentOverride = ReadText(scope, item, "argumentOverride");
                var instructions = ReadInstructions(scope, item.Find("instructions"));

                hook = new ModifyHook(id, name, hookName, description, category, assembly, type, signature, msilHash, flagged, flagReason, baseName, order, fingerprint, disabled)
                {
                    InjectionIndex = injectionIndex,
                    IndexBase = indexBase,
                    RemoveCount = removeCount,
                    Instructions = instructions,
                    ArgumentOverride = argumentOverride
                };
            }
            else if (kind == typeof(InitOxideHook))
            {
                hook = new InitOxideHook(id, name, hookName, description, category, assembly, type, signature, msilHash, flagged, flagReason, baseName, order, fingerprint, disabled)
                {
                    InjectionIndex = injectionIndex,
                    IndexBase = indexBase
                };
            }
            else if (kind == typeof(CSharpHook))
            {
                var mode = OptionalEnum<CSharpHookMode>(scope, item, "mode");
                var replaceCount = OptionalInt(scope, item, "replaceCount");
                var usings = StringArray(scope, item, "usings");
                var locals = ReadLocals(scope, item.Find("locals"));
                var source = StringArray(scope, item, "source");

                hook = new CSharpHook(id, name, hookName, description, category, assembly, type, signature, msilHash, flagged, flagReason, baseName, order, fingerprint, disabled)
                {
                    InjectionIndex = injectionIndex,
                    Mode = mode,
                    ReplaceCount = replaceCount,
                    Usings = usings,
                    Locals = locals,
                    Source = source
                };
            }

            return scope.Failed ? null : hook;
        }

        private ImmutableArray<SnippetLocal> ReadLocals(ImportScope scope, LegacyJsonValue? node)
        {
            if (node is null || node.IsNull)
            {
                return [];
            }

            if (node.Kind != LegacyJsonKind.Array)
            {
                Fail(scope, $"'locals' of {scope.Subject} must be an array; it is skipped.", node);

                return [];
            }

            var locals = ImmutableArray.CreateBuilder<SnippetLocal>(node.Items.Count);
            foreach (var item in node.Items)
            {
                if (item.Kind != LegacyJsonKind.Object)
                {
                    Fail(scope, $"A local of {scope.Subject} must be an object; the hook is skipped.", item);
                    continue;
                }

                var name = RequiredString(scope, item, "name");
                var index = RequiredInt(scope, item, "index");
                var type = RequiredString(scope, item, "type");
                var field = OptionalString(scope, item, "field");
                if (name is not null && type is not null)
                {
                    locals.Add(new SnippetLocal(name, index, type, field));
                }
            }

            return locals.ToImmutable();
        }

        /// <summary>
        /// A mandatory 32-bit integer; the model requires it, so a missing value is a diagnostic and not a default.
        /// </summary>
        private int RequiredInt(ImportScope scope, LegacyJsonValue obj, string property)
        {
            var node = obj.Find(property);
            if (node is null || node.IsNull)
            {
                Fail(scope, $"{scope.Subject} has no '{property}'; it is skipped.", obj);

                return 0;
            }

            return OptionalInt(scope, obj, property);
        }
    }
}
