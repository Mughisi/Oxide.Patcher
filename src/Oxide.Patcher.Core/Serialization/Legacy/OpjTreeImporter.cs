using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// Typed, position-reporting access to a <see cref="LegacyJsonValue"/> tree, shared by the v1 and v2 readers.
/// Nothing here throws for bad input: a problem is reported as a diagnostic with line and column and the
/// owning <see cref="ImportScope"/> is marked failed.
/// </summary>
internal abstract class OpjTreeImporter(LegacyLineMap lines, List<Diagnostic> diagnostics)
{
    protected MethodSignature? ReadSignature(ImportScope scope, LegacyJsonValue body)
    {
        var node = body.Find("Signature");
        if (node is not { Kind: LegacyJsonKind.Object })
        {
            Fail(scope, $"{scope.Subject} has no 'Signature' object; it is skipped.", node ?? body);

            return null;
        }

        var exposure = OptionalEnum<MethodExposure>(scope, node, "Exposure");
        var name = RequiredString(scope, node, "Name");
        var returnType = RequiredString(scope, node, "ReturnType");
        var parameters = StringArray(scope, node, "Parameters");

        return name is null || returnType is null
            ? null
            : new MethodSignature(exposure, returnType, name, parameters);
    }

    protected Deprecation? ReadDeprecation(ImportScope scope, LegacyJsonValue body)
    {
        var node = body.Find("Deprecation");
        if (node is null || node.IsNull)
        {
            return null;
        }

        if (node.Kind != LegacyJsonKind.Object)
        {
            Fail(scope, $"'Deprecation' of {scope.Subject} must be an object; the hook is skipped.", node);

            return null;
        }

        var replacement = OptionalString(scope, node, "ReplacementHook") ?? string.Empty;
        var dateNode = node.Find("RemovalDate");
        var date = default(DateTime);
        if (dateNode is { IsNull: false })
        {
            if (dateNode.Kind != LegacyJsonKind.String
                || !DateTime.TryParse(dateNode.Text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out date))
            {
                Fail(scope, $"'RemovalDate' of {scope.Subject} is not a date; the hook is skipped.", dateNode);
            }
        }

        return new Deprecation(replacement, date);
    }

    protected ImmutableArray<InstructionData> ReadInstructions(ImportScope scope, LegacyJsonValue? node)
    {
        if (node is null || node.IsNull)
        {
            return [];
        }

        if (node.Kind != LegacyJsonKind.Array)
        {
            Fail(scope, $"'Instructions' of {scope.Subject} must be an array; the hook is skipped.", node);

            return [];
        }

        var instructions = ImmutableArray.CreateBuilder<InstructionData>(node.Items.Count);
        foreach (var item in node.Items)
        {
            if (item.Kind != LegacyJsonKind.Object)
            {
                Fail(scope, $"An instruction of {scope.Subject} must be an object; the hook is skipped.", item);
                continue;
            }

            var opCode = RequiredString(scope, item, "OpCode");
            var opType = OptionalEnum<OpType>(scope, item, "OpType");
            var operand = ReadOperand(scope, item.Find("Operand"));
            var referencesNew = OptionalBool(scope, item, "ReferencesNewInstruction");
            if (opCode is not null)
            {
                instructions.Add(new InstructionData(opCode, opType, operand, referencesNew));
            }
        }

        return instructions.ToImmutable();
    }

    /// <summary>
    /// Normalises an operand to null, a string or a long, the only shapes the legacy files contain.
    /// </summary>
    protected object? ReadOperand(ImportScope scope, LegacyJsonValue? node)
    {
        if (node is null || node.IsNull)
        {
            return null;
        }

        if (node.Kind == LegacyJsonKind.String)
        {
            return node.Text;
        }

        if (node.Kind == LegacyJsonKind.Number
            && long.TryParse(node.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
        {
            return number;
        }

        Fail(scope, $"An instruction operand of {scope.Subject} must be a string, an integer or null; the hook is skipped.", node);

        return null;
    }

    protected ImmutableArray<ModifierDefinition> ReadModifiers(LegacyJsonValue? node, string manifestAssembly)
    {
        if (node is null || node.IsNull)
        {
            return [];
        }

        if (node.Kind != LegacyJsonKind.Array)
        {
            Report(DiagnosticCodes.InvalidManifest, Severity.Error, $"'Modifiers' of '{manifestAssembly}' must be an array.", node, assembly: manifestAssembly);

            return [];
        }

        var modifiers = ImmutableArray.CreateBuilder<ModifierDefinition>(node.Items.Count);
        foreach (var item in node.Items)
        {
            var modifier = ReadModifier(item, manifestAssembly);
            if (modifier is not null)
            {
                modifiers.Add(modifier);
            }
        }

        return modifiers.ToImmutable();
    }

    protected ModifierDefinition? ReadModifier(LegacyJsonValue item, string manifestAssembly)
    {
        if (item.Kind != LegacyJsonKind.Object)
        {
            Report(DiagnosticCodes.InvalidModifier, Severity.Error, $"A modifier of '{manifestAssembly}' must be a JSON object; it is skipped.", item, assembly: manifestAssembly);

            return null;
        }

        var shown = item.Find("Name") is { Kind: LegacyJsonKind.String, Text: { Length: > 0 } text } ? $"'{text}'" : "(unnamed)";
        var scope = new ImportScope(DiagnosticCodes.InvalidModifier, $"modifier {shown}", manifestAssembly);
        var name = RequiredString(scope, item, "Name");
        var assembly = OptionalString(scope, item, "AssemblyName") ?? manifestAssembly;
        var type = RequiredString(scope, item, "TypeName");
        var modifierType = OptionalEnum<ModifierType>(scope, item, "Type");
        var targetExposure = ExposureArray(scope, item, "TargetExposure");
        var flagged = OptionalBool(scope, item, "Flagged");
        var flagReason = ReadText(scope, item, "FlagReason");
        var msilHash = OptionalString(scope, item, "MSILHash") ?? string.Empty;

        ModifierSignature? signature = null;
        var signatureNode = item.Find("Signature");
        if (signatureNode is not { Kind: LegacyJsonKind.Object })
        {
            Fail(scope, $"{scope.Subject} has no 'Signature' object; it is skipped.", signatureNode ?? item);
        }
        else
        {
            var exposure = ExposureArray(scope, signatureNode, "Exposure");
            var signatureName = RequiredString(scope, signatureNode, "Name");
            var fullTypeName = RequiredString(scope, signatureNode, "FullTypeName");
            var parameters = StringArray(scope, signatureNode, "Parameters");
            if (signatureName is not null && fullTypeName is not null)
            {
                // The contract's order: exposure, name, type name, parameters (the legacy constructor differs).
                signature = new ModifierSignature(exposure, signatureName, fullTypeName, parameters);
            }
        }

        if (scope.Failed || name is null || type is null || signature is null)
        {
            return null;
        }

        return new ModifierDefinition(name, assembly, type, modifierType, targetExposure, signature, msilHash, flagged, flagReason);
    }

    protected ImmutableArray<NewField> ReadFields(LegacyJsonValue? node, string manifestAssembly)
    {
        if (node is null || node.IsNull)
        {
            return [];
        }

        if (node.Kind != LegacyJsonKind.Array)
        {
            Report(DiagnosticCodes.InvalidManifest, Severity.Error, $"'Fields' of '{manifestAssembly}' must be an array.", node, assembly: manifestAssembly);

            return [];
        }

        var fields = ImmutableArray.CreateBuilder<NewField>(node.Items.Count);
        foreach (var item in node.Items)
        {
            if (item.Kind != LegacyJsonKind.Object)
            {
                Report(DiagnosticCodes.InvalidField, Severity.Error, $"A new field of '{manifestAssembly}' must be a JSON object; it is skipped.", item, assembly: manifestAssembly);
                continue;
            }

            var shown = item.Find("Name") is { Kind: LegacyJsonKind.String, Text: { Length: > 0 } text } ? $"'{text}'" : "(unnamed)";
            var scope = new ImportScope(DiagnosticCodes.InvalidField, $"new field {shown}", manifestAssembly);
            var name = RequiredString(scope, item, "Name");
            var assembly = OptionalString(scope, item, "AssemblyName") ?? manifestAssembly;
            var type = RequiredString(scope, item, "TypeName");
            var fieldType = RequiredString(scope, item, "FieldType");
            var flagged = OptionalBool(scope, item, "Flagged");
            var flagReason = ReadText(scope, item, "FlagReason");
            if (!scope.Failed && name is not null && type is not null && fieldType is not null)
            {
                fields.Add(new NewField(name, assembly, type, fieldType, flagged, flagReason));
            }
        }

        return fields.ToImmutable();
    }

    protected string? RequiredString(ImportScope scope, LegacyJsonValue obj, string property)
    {
        var node = obj.Find(property);
        if (node is { Kind: LegacyJsonKind.String, Text: { Length: > 0 } text })
        {
            return text;
        }

        Fail(
            scope,
            node is null || node.IsNull || node.Kind == LegacyJsonKind.String
                ? $"{scope.Subject} has no '{property}'; it is skipped."
                : $"'{property}' of {scope.Subject} must be a string; it is skipped.",
            node ?? obj);

        return null;
    }

    /// <summary>
    /// A text field: a string, or an array of strings that are the lines of the text.
    /// </summary>
    protected string? ReadText(ImportScope scope, LegacyJsonValue obj, string property)
    {
        var node = obj.Find(property);
        if (node is null || node.IsNull)
        {
            return null;
        }

        if (node.Kind == LegacyJsonKind.String)
        {
            return node.Text;
        }

        if (node.Kind == LegacyJsonKind.Array && node.Items.TrueForAll(static i => i.Kind == LegacyJsonKind.String))
        {
            return string.Join('\n', node.Items.Select(static i => i.Text));
        }

        Fail(scope, $"'{property}' of {scope.Subject} must be a string or an array of strings; it is skipped.", node);

        return null;
    }

    protected string? OptionalString(ImportScope scope, LegacyJsonValue obj, string property)
    {
        var node = obj.Find(property);
        if (node is null || node.IsNull)
        {
            return null;
        }

        if (node.Kind == LegacyJsonKind.String)
        {
            return node.Text;
        }

        Fail(scope, $"'{property}' of {scope.Subject} must be a string; it is skipped.", node);

        return null;
    }

    protected bool OptionalBool(ImportScope scope, LegacyJsonValue obj, string property)
    {
        var node = obj.Find(property);
        switch (node?.Kind)
        {
            case null:
            case LegacyJsonKind.Null:
                return false;
            case LegacyJsonKind.True:
                return true;
            case LegacyJsonKind.False:
                return false;
            default:
                Fail(scope, $"'{property}' of {scope.Subject} must be true or false; it is skipped.", node);

                return false;
        }
    }

    protected int OptionalInt(ImportScope scope, LegacyJsonValue obj, string property)
    {
        var node = obj.Find(property);
        if (node is null || node.IsNull)
        {
            return 0;
        }

        if (node.Kind == LegacyJsonKind.Number
            && int.TryParse(node.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        Fail(scope, $"'{property}' of {scope.Subject} must be a 32-bit integer; it is skipped.", node);

        return 0;
    }

    protected T OptionalEnum<T>(ImportScope scope, LegacyJsonValue obj, string property)
        where T : struct, Enum
    {
        var node = obj.Find(property);
        if (node is null || node.IsNull)
        {
            return default;
        }

        return ParseEnum<T>(scope, node, property, out var value) ? value : default;
    }

    /// <summary>
    /// Accepts the legacy numbers and, like the legacy string enum converter, member names (case-insensitive).
    /// A number must fit the enumeration's underlying <see cref="int"/> and be a defined member; a string must be
    /// exactly one member name (no numbers in quotes, no comma separated lists).
    /// </summary>
    protected bool ParseEnum<T>(ImportScope scope, LegacyJsonValue node, string property, out T value)
        where T : struct, Enum
    {
        if (TryParseEnum(node, out value))
        {
            return true;
        }

        var shown = node.Kind is LegacyJsonKind.Number or LegacyJsonKind.String ? $"'{node.Text}'" : "a value of the wrong type";
        Report(
            DiagnosticCodes.InvalidEnumValue,
            Severity.Error,
            $"'{property}' of {scope.Subject} is {shown}, which is not a valid {typeof(T).Name}; it is skipped.",
            node,
            scope.Hook,
            scope.Assembly);
        scope.Failed = true;

        return false;
    }

    /// <summary>
    /// The parsing rule of <see cref="ParseEnum{T}"/> without the reporting.
    /// </summary>
    protected static bool TryParseEnum<T>(LegacyJsonValue node, out T value)
        where T : struct, Enum
    {
        value = default;
        if (node.Kind == LegacyJsonKind.Number)
        {
            // Enum.ToObject wraps a number that does not fit the underlying type, so range-check first.
            if (Enum.GetUnderlyingType(typeof(T)) == typeof(int)
                && long.TryParse(node.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                && number is >= int.MinValue and <= int.MaxValue
                && Enum.IsDefined(typeof(T), (int)number))
            {
                value = (T)Enum.ToObject(typeof(T), (int)number);

                return true;
            }

            return false;
        }

        if (node.Kind == LegacyJsonKind.String && node.Text is { Length: > 0 } text)
        {
            foreach (var name in Enum.GetNames<T>())
            {
                if (string.Equals(name, text, StringComparison.OrdinalIgnoreCase))
                {
                    value = Enum.Parse<T>(name);

                    return true;
                }
            }
        }

        return false;
    }

    protected ImmutableArray<string> StringArray(ImportScope scope, LegacyJsonValue obj, string property)
    {
        var node = obj.Find(property);
        if (node is null || node.IsNull)
        {
            return [];
        }

        if (node.Kind != LegacyJsonKind.Array)
        {
            Fail(scope, $"'{property}' of {scope.Subject} must be an array of strings; it is skipped.", node);

            return [];
        }

        var values = ImmutableArray.CreateBuilder<string>(node.Items.Count);
        foreach (var item in node.Items)
        {
            if (item.Kind == LegacyJsonKind.String && item.Text is not null)
            {
                values.Add(item.Text);
            }
            else
            {
                Fail(scope, $"'{property}' of {scope.Subject} must hold only strings; it is skipped.", item);
            }
        }

        return values.ToImmutable();
    }

    protected ImmutableArray<Exposure> ExposureArray(ImportScope scope, LegacyJsonValue obj, string property)
    {
        var node = obj.Find(property);
        if (node is null || node.IsNull)
        {
            return [];
        }

        if (node.Kind != LegacyJsonKind.Array)
        {
            Fail(scope, $"'{property}' of {scope.Subject} must be an array; it is skipped.", node);

            return [];
        }

        var values = ImmutableArray.CreateBuilder<Exposure>(node.Items.Count);
        foreach (var item in node.Items)
        {
            if (ParseEnum<Exposure>(scope, item, property, out var exposure))
            {
                values.Add(exposure);
            }
        }

        return values.ToImmutable();
    }

    protected static bool HasName(string kind, string expected) =>
        string.Equals(kind, expected, StringComparison.OrdinalIgnoreCase);

    protected void Fail(ImportScope scope, string message, LegacyJsonValue at)
    {
        scope.Failed = true;
        Report(scope.Code, Severity.Error, message, at, scope.Hook, scope.Assembly);
    }

    protected void Report(string code, Severity severity, string message, LegacyJsonValue at, HookId? hook = null, string? assembly = null)
    {
        var (line, column) = lines.Locate(at.Offset);
        diagnostics.Add(new Diagnostic(code, severity, message, hook, assembly, line, column));
    }
}
