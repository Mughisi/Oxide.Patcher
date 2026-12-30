using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2.Dto;

/// <summary>
/// One flat shape for every hook kind: <c>type</c> is the discriminator, kind-specific values are null for the other kinds.
/// </summary>
internal sealed class HookDto
{
    [JsonPropertyName("type")]
    [JsonPropertyOrder(1)]
    public required string Type { get; init; }

    [JsonPropertyName("id")]
    [JsonPropertyOrder(2)]
    public required string Id { get; init; }

    [JsonPropertyName("name")]
    [JsonPropertyOrder(3)]
    public required string Name { get; init; }

    [JsonPropertyName("hookName")]
    [JsonPropertyOrder(4)]
    public required string HookName { get; init; }

    [JsonPropertyName("description")]
    [JsonPropertyOrder(5)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(TextLinesConverter))]
    public string? Description { get; init; }

    [JsonPropertyName("category")]
    [JsonPropertyOrder(6)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Category { get; init; }

    [JsonPropertyName("assemblyName")]
    [JsonPropertyOrder(7)]
    public required string AssemblyName { get; init; }

    [JsonPropertyName("typeName")]
    [JsonPropertyOrder(8)]
    public required string TypeName { get; init; }

    [JsonPropertyName("signature")]
    [JsonPropertyOrder(9)]
    public required SignatureDto Signature { get; init; }

    [JsonPropertyName("msilHash")]
    [JsonPropertyOrder(10)]
    public required string MsilHash { get; init; }

    [JsonPropertyName("flagged")]
    [JsonPropertyOrder(11)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Flagged { get; init; }

    [JsonPropertyName("flagReason")]
    [JsonPropertyOrder(12)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(TextLinesConverter))]
    public string? FlagReason { get; init; }

    [JsonPropertyName("baseHookName")]
    [JsonPropertyOrder(13)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BaseHookName { get; init; }

    [JsonPropertyName("order")]
    [JsonPropertyOrder(14)]
    public required int Order { get; init; }

    [JsonPropertyName("contextFingerprint")]
    [JsonPropertyOrder(15)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContextFingerprint { get; init; }

    [JsonPropertyName("disabled")]
    [JsonPropertyOrder(16)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Disabled { get; init; }

    [JsonPropertyName("injectionIndex")]
    [JsonPropertyOrder(17)]
    public required int InjectionIndex { get; init; }

    [JsonPropertyName("indexBase")]
    [JsonPropertyOrder(18)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IndexBase { get; init; }

    [JsonPropertyName("returnBehavior")]
    [JsonPropertyOrder(19)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReturnBehavior { get; init; }

    [JsonPropertyName("argumentBehavior")]
    [JsonPropertyOrder(20)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArgumentBehavior { get; init; }

    [JsonPropertyName("argumentString")]
    [JsonPropertyOrder(21)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArgumentString { get; init; }

    [JsonPropertyName("deprecation")]
    [JsonPropertyOrder(22)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeprecationDto? Deprecation { get; init; }

    [JsonPropertyName("removeCount")]
    [JsonPropertyOrder(23)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RemoveCount { get; init; }

    [JsonPropertyName("argumentOverride")]
    [JsonPropertyOrder(24)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(TextLinesConverter))]
    public string? ArgumentOverride { get; init; }

    [JsonPropertyName("instructions")]
    [JsonPropertyOrder(25)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<InstructionDto>? Instructions { get; init; }

    [JsonPropertyName("mode")]
    [JsonPropertyOrder(26)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode { get; init; }

    [JsonPropertyName("replaceCount")]
    [JsonPropertyOrder(27)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ReplaceCount { get; init; }

    [JsonPropertyName("usings")]
    [JsonPropertyOrder(28)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Usings { get; init; }

    [JsonPropertyName("locals")]
    [JsonPropertyOrder(29)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SnippetLocalDto>? Locals { get; init; }

    [JsonPropertyName("source")]
    [JsonPropertyOrder(30)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Source { get; init; }
}
