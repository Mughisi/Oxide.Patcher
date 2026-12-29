using System.Text.RegularExpressions;
using Mono.Cecil.Cil;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The ways the output of the new appliers is allowed to differ from the legacy tool's, as lines of <c>IlAssert.DumpFull</c>. Each is a
/// narrow rewrite of the legacy line, so a difference of any other kind still fails a comparison.
/// </summary>
internal static partial class LegacyComparison
{
    /// <summary>
    /// The one method of the real Rust project where an argument string names a member the hooked method may not access: both hooks of
    /// <c>BasePlayer::StopServerDemoRecording</c> read <c>this.net.connection.RecordFilename</c>, and legacy took the protected field
    /// <c>recordFilename</c> of <c>Network.Connection</c> (Mono does not check), where the new engine calls the public property
    /// (<see cref="MemberAccess"/>).
    /// </summary>
    public const string AccessibleMemberMethod = "BasePlayer::StopServerDemoRecording";

    /// <summary>
    /// A legacy dump line with that field read written as the property call the new engine emits; any other line as it is.
    /// </summary>
    public static string AccessibleMember(string line) => ProtectedFieldRead().Replace(line, "callvirt System.String Network.Connection::get_RecordFilename() @$1|");

    [GeneratedRegex(@"^ldfld System\.String Network\.Connection::recordFilename @(.*)$", RegexOptions.Multiline)]
    private static partial Regex ProtectedFieldRead();

    /// <summary>
    /// Points the jumps of a legacy body that target an instruction no longer in it at the instruction the shipped legacy binary jumps to. The
    /// legacy tool redirected only the jumps to the first removed instruction; the others kept pointing at the removed instruction, and Cecil
    /// wrote that instruction's stale offset, so the jump lands on whichever instruction of the written body is at that offset. This does the
    /// same, on the legacy side only, and only for a target that is not in the body.
    /// </summary>
    /// <param name="body">The legacy method body, after all its hooks.</param>
    /// <returns>How many jumps (branch operands and switch table entries) were pointed at the instruction at their stale offset.</returns>
    public static int ResolveStaleTargets(MethodBody body)
    {
        var present = new HashSet<Instruction>(body.Instructions);
        var atOffset = new Dictionary<int, Instruction>();
        var offset = 0;
        foreach (var instruction in body.Instructions)
        {
            atOffset[offset] = instruction;
            offset += instruction.GetSize();
        }

        var resolved = 0;
        Instruction Resolve(Instruction target)
        {
            if (present.Contains(target) || !atOffset.TryGetValue(target.Offset, out var found))
            {
                return target;
            }

            resolved++;

            return found;
        }

        foreach (var instruction in body.Instructions)
        {
            if (instruction.Operand is Instruction single)
            {
                instruction.Operand = Resolve(single);
            }
            else if (instruction.Operand is Instruction[] table)
            {
                for (var i = 0; i < table.Length; i++)
                {
                    table[i] = Resolve(table[i]);
                }
            }
        }

        return resolved;
    }

    /// <summary>
    /// The legacy dump with the scope of a boxed <c>System.Boolean</c> as the runtime of the legacy tool named it.
    /// </summary>
    public static string BoxedBooleanScope(string line) =>
        line.StartsWith("box System.Boolean ", StringComparison.Ordinal) ? line.Replace("@System.Private.CoreLib", "@mscorlib", StringComparison.Ordinal) : line;

    /// <summary>
    /// The legacy dump line with the scope names that spell the assembly being patched as an assembly reference spelled as the module itself.
    /// </summary>
    public static string SelfReferenceScope(string line, string assemblyName, string moduleName)
    {
        var at = line.IndexOf(" @", StringComparison.Ordinal);
        if (at < 0)
        {
            return line;
        }

        var scopes = Regex.Replace(line[(at + 2)..], "(?<![^|,])" + Regex.Escape(assemblyName) + "(?![^|,])", moduleName);

        return line[..(at + 2)] + scopes;
    }
}
