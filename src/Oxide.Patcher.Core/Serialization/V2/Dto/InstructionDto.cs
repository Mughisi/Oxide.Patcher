using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2.Dto;

internal sealed class InstructionDto
{
    [JsonPropertyName("opCode")]
    [JsonPropertyOrder(1)]
    public required string OpCode { get; init; }

    [JsonPropertyName("opType")]
    [JsonPropertyOrder(2)]
    public required string OpType { get; init; }

    [JsonPropertyName("operand")]
    [JsonPropertyOrder(3)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(OperandConverter))]
    public object? Operand { get; init; }

    [JsonPropertyName("referencesNewInstruction")]
    [JsonPropertyOrder(4)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReferencesNewInstruction { get; init; }
}
