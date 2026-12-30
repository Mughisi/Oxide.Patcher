using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.V2.Dto;

namespace Oxide.Patcher.Serialization.V2;

/// <summary>
/// Writes a <see cref="Layer"/> as <c>.opj</c> v2 text. The output depends only on the layer's content: everything is sorted ordinally and totally, keys are
/// in a fixed order, indentation is two spaces, line endings are LF, there is no byte order mark or timestamp and the text ends with one line feed.
/// Reading it back and writing again gives the same bytes.
/// </summary>
public static class OpjV2Writer
{
    private const string _dateFormat = "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'";

    /// <summary>
    /// Writes <paramref name="layer"/> as UTF-8 <c>.opj</c> v2.
    /// </summary>
    /// <param name="layer">The layer to write.</param>
    /// <returns>The file contents.</returns>
    /// <exception cref="InvalidOperationException">An instruction operand is not null, a string or an integer.</exception>
    public static byte[] Write(Layer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);

        var file = new LayerFileDto
        {
            Schema = OpjSchema.CurrentLayerSchema,
            Layer = new LayerHeaderDto
            {
                Name = layer.Name,
                ReadOnly = layer.ReadOnly,
                TargetBuild = layer.TargetBuild
            },
            Manifests = [.. Items(layer.Manifests).OrderBy(static m => m.AssemblyName, StringComparer.Ordinal).Select(ToDto)]
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(file, OpjJsonContext.Deterministic.LayerFileDto);
        var bytes = new byte[json.Length + 1];
        json.CopyTo(bytes, 0);
        bytes[^1] = (byte)'\n';

        return bytes;
    }

    /// <summary>
    /// An array that may be the default (uninitialised) value, as a sequence.
    /// </summary>
    internal static ImmutableArray<T> Items<T>(ImmutableArray<T> array) => array.IsDefault ? [] : array;

    private static ManifestDto ToDto(Manifest manifest) => new()
    {
        AssemblyName = manifest.AssemblyName,
        Hooks = [.. Items(manifest.Hooks).Order(HookComparer.Instance).Select(ToDto)],
        Modifiers = [.. Items(manifest.Modifiers).Order(ModifierComparer.Instance).Select(ToDto)],
        Fields = [.. Items(manifest.Fields).OrderBy(static f => f.AssemblyName, StringComparer.Ordinal)
            .ThenBy(static f => f.TypeName, StringComparer.Ordinal)
            .ThenBy(static f => f.Name, StringComparer.Ordinal)
            .ThenBy(static f => f.FieldType, StringComparer.Ordinal)
            .Select(ToDto)]
    };

    private static HookDto ToDto(HookDefinition hook)
    {
        var simple = hook as SimpleHook;
        var modify = hook as ModifyHook;
        var csharp = hook as CSharpHook;
        var (injectionIndex, indexBase) = hook switch
        {
            SimpleHook h => (h.InjectionIndex, (IndexBase?)h.IndexBase),
            ModifyHook h => (h.InjectionIndex, h.IndexBase),
            InitOxideHook h => (h.InjectionIndex, h.IndexBase),
            CSharpHook h => (h.InjectionIndex, null),
            _ => throw new InvalidOperationException($"The hook type {hook.GetType().Name} has no entry in the .opj hook type table.")
        };

        return new HookDto
        {
            Type = OpjSchema.HookKindName(hook),
            Id = hook.Id.Value,
            Name = hook.Name,
            HookName = hook.HookName,
            Description = hook.Description,
            Category = hook.Category,
            AssemblyName = hook.AssemblyName,
            TypeName = hook.TypeName,
            Signature = new SignatureDto
            {
                Exposure = hook.Signature.Exposure.ToString(),
                ReturnType = hook.Signature.ReturnType,
                Name = hook.Signature.Name,
                Parameters = [.. Items(hook.Signature.Parameters)]
            },
            MsilHash = hook.MsilHash,
            Flagged = hook.Flagged ? true : null,
            FlagReason = hook.FlagReason,
            BaseHookName = hook.BaseHookName,
            Order = hook.Order,
            ContextFingerprint = hook.ContextFingerprint,
            Disabled = hook.Disabled ? true : null,
            InjectionIndex = injectionIndex,
            IndexBase = indexBase?.ToString(),
            ReturnBehavior = simple?.ReturnBehavior.ToString(),
            ArgumentBehavior = simple?.ArgumentBehavior.ToString(),
            ArgumentString = simple?.ArgumentString,
            Deprecation = simple?.Deprecation is { } deprecation
                ? new DeprecationDto { ReplacementHook = deprecation.ReplacementHook, RemovalDate = FormatDate(deprecation.RemovalDate) }
                : null,
            RemoveCount = modify?.RemoveCount,
            ArgumentOverride = modify?.ArgumentOverride,
            Instructions = modify is null ? null : [.. Items(modify.Instructions).Select(ToDto)],
            Mode = csharp?.Mode.ToString(),
            ReplaceCount = csharp?.ReplaceCount,
            Usings = csharp is null ? null : Items(csharp.Usings),
            Locals = csharp is null ? null : [.. Items(csharp.Locals).Select(ToDto)],
            Source = csharp is null ? null : Items(csharp.Source)
        };
    }

    private static SnippetLocalDto ToDto(SnippetLocal local) => new()
    {
        Name = local.Name,
        Index = local.Index,
        Type = local.Type,
        Field = local.Field
    };

    private static InstructionDto ToDto(InstructionData instruction) => new()
    {
        OpCode = instruction.OpCode,
        OpType = instruction.OpType.ToString(),
        Operand = NormaliseOperand(instruction.Operand),
        ReferencesNewInstruction = instruction.ReferencesNewInstruction ? true : null
    };

    private static ModifierDto ToDto(ModifierDefinition modifier) => new()
    {
        Name = modifier.Name,
        AssemblyName = modifier.AssemblyName,
        TypeName = modifier.TypeName,
        Type = modifier.Type.ToString(),
        TargetExposure = [.. Items(modifier.TargetExposure).Select(static e => (int)e)],
        Signature = new ModifierSignatureDto
        {
            Exposure = [.. Items(modifier.Signature.Exposure).Select(static e => (int)e)],
            Name = modifier.Signature.Name,
            FullTypeName = modifier.Signature.FullTypeName,
            Parameters = [.. Items(modifier.Signature.Parameters)]
        },
        MsilHash = modifier.MsilHash,
        Flagged = modifier.Flagged ? true : null,
        FlagReason = modifier.FlagReason
    };

    private static FieldDto ToDto(NewField field) => new()
    {
        Name = field.Name,
        AssemblyName = field.AssemblyName,
        TypeName = field.TypeName,
        FieldType = field.FieldType,
        Flagged = field.Flagged ? true : null,
        FlagReason = field.FlagReason
    };

    /// <summary>
    /// Integral operands of any width become <see cref="long"/>; anything but null, string and integers is refused.
    /// </summary>
    private static object? NormaliseOperand(object? operand) => operand switch
    {
        null => null,
        string or long => operand,
        sbyte or byte or short or ushort or int or uint => Convert.ToInt64(operand, CultureInfo.InvariantCulture),
        ulong number when number <= long.MaxValue => (long)number,
        _ => throw new InvalidOperationException($"An instruction operand of type {operand.GetType().Name} cannot be stored; only null, string and integers are supported.")
    };

    /// <summary>
    /// ISO 8601 in UTC with the shortest exact fraction; an unspecified kind is taken to be UTC, a local time is converted.
    /// </summary>
    private static string FormatDate(DateTime value)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Local => value.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            _ => value
        };

        return utc.ToString(_dateFormat, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Orders hooks by (type, method, signature, order, name, id), all ordinal, so no two distinct hooks tie.
    /// </summary>
    private sealed class HookComparer : IComparer<HookDefinition>
    {
        public static HookComparer Instance { get; } = new();

        public int Compare(HookDefinition? x, HookDefinition? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            var result = string.CompareOrdinal(x.AssemblyName, y.AssemblyName);
            if (result == 0)
            {
                result = string.CompareOrdinal(x.TypeName, y.TypeName);
            }

            if (result == 0)
            {
                result = string.CompareOrdinal(x.Signature.Name, y.Signature.Name);
            }

            if (result == 0)
            {
                result = string.CompareOrdinal(SignatureKey(x.Signature), SignatureKey(y.Signature));
            }

            if (result == 0)
            {
                result = x.Order.CompareTo(y.Order);
            }

            if (result == 0)
            {
                result = string.CompareOrdinal(x.Name, y.Name);
            }

            return result != 0 ? result : string.CompareOrdinal(x.Id.Value, y.Id.Value);
        }

        private static string SignatureKey(MethodSignature signature) =>
            string.Join('\u0001', [((int)signature.Exposure).ToString(CultureInfo.InvariantCulture), signature.ReturnType, .. Items(signature.Parameters)]);
    }

    /// <summary>
    /// Orders modifiers ordinally by assembly, type, name, kind, signature, target exposure and hash, so overloads of one method do not tie.
    /// </summary>
    private sealed class ModifierComparer : IComparer<ModifierDefinition>
    {
        public static ModifierComparer Instance { get; } = new();

        public int Compare(ModifierDefinition? x, ModifierDefinition? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            var result = string.CompareOrdinal(x.AssemblyName, y.AssemblyName);
            result = result != 0 ? result : string.CompareOrdinal(x.TypeName, y.TypeName);
            result = result != 0 ? result : string.CompareOrdinal(x.Name, y.Name);
            result = result != 0 ? result : ((int)x.Type).CompareTo((int)y.Type);
            result = result != 0 ? result : string.CompareOrdinal(x.Signature.Name, y.Signature.Name);
            result = result != 0 ? result : string.CompareOrdinal(x.Signature.FullTypeName, y.Signature.FullTypeName);
            result = result != 0 ? result : string.CompareOrdinal(Join(x.Signature.Parameters), Join(y.Signature.Parameters));
            result = result != 0 ? result : string.CompareOrdinal(Join(x.Signature.Exposure), Join(y.Signature.Exposure));
            result = result != 0 ? result : string.CompareOrdinal(Join(x.TargetExposure), Join(y.TargetExposure));

            return result != 0 ? result : string.CompareOrdinal(x.MsilHash, y.MsilHash);
        }

        private static string Join(ImmutableArray<string> values) => string.Join('\u0001', Items(values));

        private static string Join(ImmutableArray<Exposure> values) =>
            string.Join(',', Items(values).Select(static e => ((int)e).ToString(CultureInfo.InvariantCulture)));
    }
}
