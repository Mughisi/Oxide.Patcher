using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// Reads a legacy <c>.opj</c> (v1) project file into the immutable model. The reader never throws for bad
/// input: a damaged hook, modifier or field is reported as a <see cref="Diagnostic"/> with the line and column
/// of the problem and skipped while everything else still loads.
/// </summary>
public static class LegacyOpjReader
{
    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// Reads a legacy v1 project.
    /// </summary>
    /// <param name="utf8Json">The file contents; a leading UTF-8 byte order mark is ignored.</param>
    /// <param name="targetDirectoryOverride">Replaces the file's <c>TargetDirectory</c> when it is not null or white space.</param>
    /// <param name="layerName">Name of the single layer that receives the manifests.</param>
    /// <returns>
    /// The project (null only when the file is not JSON or not a project at all) and the diagnostics.
    /// The project has one <see cref="LayerRole.Base"/> layer, not read-only. Hooks get their position in the
    /// manifest's list as <see cref="HookDefinition.Order"/> (a skipped hook leaves a gap),
    /// <see cref="IndexBase.Modified"/>, a <see cref="HookId"/> and a name that is unique within the assembly.
    /// </returns>
    public static (Project? Project, ImmutableArray<Diagnostic> Diagnostics) Read(
        ReadOnlyMemory<byte> utf8Json,
        string? targetDirectoryOverride = null,
        string layerName = "legacy")
    {
        ArgumentNullException.ThrowIfNull(layerName);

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
                    $"The project file is not valid JSON: {error.Message}",
                    Line: error.Line,
                    Column: error.Column));

                return (null, [.. diagnostics]);
            }

            var importer = new Importer(lines, diagnostics);
            var project = importer.ReadProject(root, targetDirectoryOverride, layerName);

            return (project, [.. diagnostics]);
        }
#pragma warning disable CA1031 // The reader boundary: no input may crash the caller; the failure is returned as a diagnostic.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            diagnostics.Add(new Diagnostic(
                DiagnosticCodes.InvalidProjectFile,
                Severity.Error,
                $"Unexpected failure while reading the project file: {ex.Message}"));

            return (null, [.. diagnostics]);
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// A parsed hook waiting for name de-duplication, which is why its record is built later.
    /// </summary>
    private sealed class HookDraft(string name, LegacyJsonValue nameNode, string? baseHookName, LegacyJsonValue? baseNode, int order,
        string assembly, string type, MethodSignature signature, Func<string, HookDefinition> build)
    {
        public string Name { get; } = name;

        public LegacyJsonValue NameNode { get; } = nameNode;

        public string? BaseHookName { get; } = baseHookName;

        public LegacyJsonValue? BaseNode { get; } = baseNode;

        public int Order { get; } = order;

        public string Assembly { get; } = assembly;

        public string Type { get; } = type;

        public MethodSignature Signature { get; } = signature;

        public Func<string, HookDefinition> Build { get; } = build;
    }

    private sealed class Importer(LegacyLineMap lines, List<Diagnostic> diagnostics) : OpjTreeImporter(lines, diagnostics)
    {
        public Project? ReadProject(LegacyJsonValue root, string? targetDirectoryOverride, string layerName)
        {
            if (root.Kind != LegacyJsonKind.Object)
            {
                Report(DiagnosticCodes.InvalidProjectFile, Severity.Error, "The project file must contain a JSON object.", root);

                return null;
            }

            var scope = new ImportScope(DiagnosticCodes.InvalidProjectFile, "project", null);
            var name = OptionalString(scope, root, "Name") ?? "Untitled Project";
            var target = OptionalString(scope, root, "TargetDirectory") ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(targetDirectoryOverride))
            {
                target = targetDirectoryOverride;
            }

            var manifests = ImmutableArray.CreateBuilder<Manifest>();
            var manifestsNode = root.Find("Manifests");
            if (manifestsNode is { IsNull: false })
            {
                if (manifestsNode.Kind != LegacyJsonKind.Array)
                {
                    Report(DiagnosticCodes.InvalidProjectFile, Severity.Error, "'Manifests' must be an array.", manifestsNode);
                }
                else
                {
                    foreach (var item in manifestsNode.Items)
                    {
                        var manifest = ReadManifest(item);
                        if (manifest is not null)
                        {
                            manifests.Add(manifest);
                        }
                    }
                }
            }

            var layer = new Layer(layerName, LayerRole.Base, false, null, manifests.ToImmutable());

            return new Project(name, target, null, [layer]);
        }

        private Manifest? ReadManifest(LegacyJsonValue node)
        {
            if (node.Kind != LegacyJsonKind.Object)
            {
                Report(DiagnosticCodes.InvalidManifest, Severity.Error, "A manifest entry must be a JSON object; it is skipped.", node);

                return null;
            }

            var scope = new ImportScope(DiagnosticCodes.InvalidManifest, "manifest", null);
            var assembly = RequiredString(scope, node, "AssemblyName");
            if (assembly is null)
            {
                return null;
            }

            scope.Assembly = assembly;
            scope.Subject = $"manifest '{assembly}'";

            return new Manifest(
                assembly,
                ReadHooks(node.Find("Hooks"), assembly),
                ReadModifiers(node.Find("Modifiers"), assembly),
                ReadFields(node.Find("Fields"), assembly));
        }

        private ImmutableArray<HookDefinition> ReadHooks(LegacyJsonValue? node, string manifestAssembly)
        {
            if (node is null || node.IsNull)
            {
                return [];
            }

            if (node.Kind != LegacyJsonKind.Array)
            {
                Report(DiagnosticCodes.InvalidManifest, Severity.Error, $"'Hooks' of '{manifestAssembly}' must be an array.", node, assembly: manifestAssembly);

                return [];
            }

            var drafts = new List<HookDraft>();
            for (var position = 0; position < node.Items.Count; position++)
            {
                var draft = ReadHook(node.Items[position], manifestAssembly, position);
                if (draft is not null)
                {
                    drafts.Add(draft);
                }
            }

            // Names must be unique per assembly; the first user of a name keeps it, later ones get " (n)".
            var taken = new HashSet<string>(drafts.Select(static d => d.Name), StringComparer.Ordinal);
            var used = new HashSet<string>(StringComparer.Ordinal);
            var hooks = ImmutableArray.CreateBuilder<HookDefinition>(drafts.Count);
            foreach (var draft in drafts)
            {
                var name = draft.Name;
                if (!used.Add(name))
                {
                    var suffix = 2;
                    do
                    {
                        name = $"{draft.Name} ({suffix++.ToString(CultureInfo.InvariantCulture)})";
                    }
                    while (taken.Contains(name) || !used.Add(name));

                    Report(
                        DiagnosticCodes.DuplicateHookName,
                        Severity.Warning,
                        $"Hook name '{draft.Name}' is used more than once in '{manifestAssembly}'; this hook was renamed to '{name}'.",
                        draft.NameNode,
                        HookId.From(draft.Assembly, draft.Type, draft.Signature, name),
                        manifestAssembly);
                }

                hooks.Add(draft.Build(name));
            }

            // A base hook is looked up by name inside the same assembly.
            var names = new HashSet<string>(hooks.Select(static h => h.Name), StringComparer.Ordinal);
            for (var i = 0; i < drafts.Count; i++)
            {
                var draft = drafts[i];
                if (draft.BaseHookName is { } baseName && !names.Contains(baseName))
                {
                    Report(
                        DiagnosticCodes.MissingBaseHook,
                        Severity.Warning,
                        $"Could not find base hook '{baseName}' for hook '{hooks[i].Name}' in '{manifestAssembly}'.",
                        draft.BaseNode ?? draft.NameNode,
                        hooks[i].Id,
                        manifestAssembly);
                }
            }

            return hooks.MoveToImmutable();
        }

        private HookDraft? ReadHook(LegacyJsonValue item, string manifestAssembly, int position)
        {
            var label = $"#{position.ToString(CultureInfo.InvariantCulture)}";
            if (item.Kind != LegacyJsonKind.Object)
            {
                Report(DiagnosticCodes.InvalidHook, Severity.Error, $"Hook {label} of '{manifestAssembly}' must be a JSON object; it is skipped.", item, assembly: manifestAssembly);

                return null;
            }

            var body = item.Find("Hook");
            if (body?.Find("Name") is { Kind: LegacyJsonKind.String, Text: { Length: > 0 } shownName })
            {
                label = $"'{shownName}'";
            }

            var scope = new ImportScope(DiagnosticCodes.InvalidHook, $"hook {label}", manifestAssembly);
            var typeNode = item.Find("Type");
            var kind = typeNode is { Kind: LegacyJsonKind.String } ? typeNode.Text : null;
            if (kind is null || (!HasName(kind, "Simple") && !HasName(kind, "Modify") && !HasName(kind, "InitOxide")))
            {
                Report(
                    DiagnosticCodes.InvalidHook,
                    Severity.Error,
                    kind is null
                        ? $"Could not read the type of {scope.Subject}; it is skipped."
                        : $"Unknown type '{kind}' for {scope.Subject}; it is skipped.",
                    typeNode ?? item,
                    assembly: manifestAssembly);

                return null;
            }

            if (body is not { Kind: LegacyJsonKind.Object })
            {
                Report(DiagnosticCodes.InvalidHook, Severity.Error, $"The 'Hook' object of {scope.Subject} is missing; it is skipped.", body ?? item, assembly: manifestAssembly);

                return null;
            }

            // Identity first, so that later problems can name the hook by its id.
            var name = RequiredString(scope, body, "Name");
            var assembly = OptionalString(scope, body, "AssemblyName") ?? manifestAssembly;
            var type = RequiredString(scope, body, "TypeName");
            var signature = ReadSignature(scope, body);
            if (name is null || type is null || signature is null)
            {
                return null;
            }

            scope.Assembly = manifestAssembly;
            scope.Hook = HookId.From(assembly, type, signature, name);

            var hookName = OptionalString(scope, body, "HookName") ?? name;
            var description = OptionalString(scope, body, "HookDescription");
            var category = OptionalString(scope, body, "HookCategory");
            var flagged = OptionalBool(scope, body, "Flagged");
            var flagReason = OptionalString(scope, body, "FlagReason");
            var msilHash = OptionalString(scope, body, "MSILHash") ?? string.Empty;
            var baseNode = body.Find("BaseHookName");
            var baseName = OptionalString(scope, body, "BaseHookName");
            if (string.IsNullOrEmpty(baseName))
            {
                baseName = null;
            }

            var injectionIndex = OptionalInt(scope, body, "InjectionIndex");
            Func<string, HookDefinition> build;

            if (HasName(kind, "Simple"))
            {
                var returnBehavior = OptionalEnum<ReturnBehavior>(scope, body, "ReturnBehavior");
                var argumentBehavior = OptionalEnum<ArgumentBehavior>(scope, body, "ArgumentBehavior");
                var argumentString = OptionalString(scope, body, "ArgumentString");
                var deprecation = ReadDeprecation(scope, body);

                if (!scope.Failed && returnBehavior == ReturnBehavior.ModifyRefArg)
                {
                    Report(
                        DiagnosticCodes.RetiredReturnBehavior,
                        Severity.Warning,
                        $"Retired return behavior 'ModifyRefArg' in {scope.Subject}; the hook is skipped.",
                        body.Find("ReturnBehavior") ?? body,
                        scope.Hook,
                        manifestAssembly);

                    return null;
                }

                build = finalName => new SimpleHook(
                    HookId.From(assembly, type, signature, finalName), finalName, hookName, description, category, assembly, type,
                    signature, msilHash, flagged, flagReason, baseName, position, null)
                {
                    InjectionIndex = injectionIndex,
                    ReturnBehavior = returnBehavior,
                    ArgumentBehavior = argumentBehavior,
                    ArgumentString = argumentString,
                    Deprecation = deprecation
                };
            }
            else if (HasName(kind, "Modify"))
            {
                var removeCount = OptionalInt(scope, body, "RemoveCount");
                var argumentOverride = OptionalString(scope, body, "ArgumentOverride");
                var instructions = ReadInstructions(scope, body.Find("Instructions"));

                build = finalName => new ModifyHook(
                    HookId.From(assembly, type, signature, finalName), finalName, hookName, description, category, assembly, type,
                    signature, msilHash, flagged, flagReason, baseName, position, null)
                {
                    InjectionIndex = injectionIndex,
                    RemoveCount = removeCount,
                    Instructions = instructions,
                    ArgumentOverride = argumentOverride
                };
            }
            else
            {
                build = finalName => new InitOxideHook(
                    HookId.From(assembly, type, signature, finalName), finalName, hookName, description, category, assembly, type,
                    signature, msilHash, flagged, flagReason, baseName, position, null)
                {
                    InjectionIndex = injectionIndex
                };
            }

            if (scope.Failed)
            {
                return null;
            }

            return new HookDraft(name, body.Find("Name")!, baseName, baseNode, position, assembly, type, signature, build);
        }

    }
}
