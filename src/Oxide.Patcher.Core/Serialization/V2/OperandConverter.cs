using System.Text.Json;
using System.Text.Json.Serialization;

namespace Oxide.Patcher.Serialization.V2;

/// <summary>
/// Writes an instruction operand, which is always null, a string or a 64-bit integer (see the writer's normalisation).
/// Reading is done by <see cref="OpjV2Reader"/>.
/// </summary>
internal sealed class OperandConverter : JsonConverter<object>
{
    public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException("Layer files are read by OpjV2Reader.");

    public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case string text:
                writer.WriteStringValue(text);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            default:
                throw new InvalidOperationException($"An instruction operand of type {value.GetType().Name} cannot be stored; only null, string and long are supported.");
        }
    }
}
