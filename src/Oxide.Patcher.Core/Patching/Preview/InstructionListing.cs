using System.Text;
using Mono.Cecil.Cil;

namespace Oxide.Patcher.Patching.Preview;

/// <summary>
/// The text of an instruction list that the legacy MSIL hash is computed over: one instruction per line as Cecil prints it
/// (<c>IL_0001: ldstr "text"</c>), every line ending in CRLF, newlines inside an operand written <c>\n</c>.
/// </summary>
/// <remarks>The text must not depend on the thread's culture.</remarks>
internal static class InstructionListing
{
    /// <summary>
    /// Formats the instructions as the text the MSIL hash is computed over.
    /// </summary>
    /// <param name="instructions">The instructions in order; their offsets and operand instructions are printed as they are.</param>
    /// <returns>The listing.</returns>
    public static string Format(IEnumerable<Instruction> instructions)
    {
        ArgumentNullException.ThrowIfNull(instructions);

        var text = new StringBuilder();
        foreach (var instruction in instructions)
        {
            // Always CRLF, so hashes match project files generated on Windows (legacy).
            text.Append(instruction.ToString().Replace("\n", "\\n", StringComparison.Ordinal)).Append("\r\n");
        }

        return text.ToString();
    }
}
