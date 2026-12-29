using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// Hand-made decompiled code and previews for the layouts, so that the tests say which line holds which instruction.
/// </summary>
internal static class LayoutCorpus
{
    /// <summary>
    /// A method with an earlier hook that returns early (instructions 0 to 5 and 5 to 6), and two statements of the game.
    /// </summary>
    public const string Hooked = "public void Heal(int amount)\n{\n    if (Interface.CallHook(\"A\", this) != null)\n    {\n        return;\n    }\n    Health += amount;\n}";

    /// <summary>
    /// The method without any hook.
    /// </summary>
    public const string Plain = "public int Heal(int amount)\n{\n    Health += amount;\n    return Health;\n}";

    public static DecompiledMethod HookedCode { get; } = Code(Hooked, (3, 0, 5), (5, 5, 6), (7, 6, 12), (8, 12, 13));

    public static DecompiledMethod PlainCode { get; } = Code(Plain, (3, 0, 6), (4, 6, 9));

    /// <summary>
    /// Code of which every instruction takes one byte.
    /// </summary>
    public static DecompiledMethod Code(string text, params (int Line, int From, int To)[] statements)
    {
        var count = statements.Max(static statement => statement.To);

        return new DecompiledMethod(
            text,
            [.. statements.Select(static s => new StatementSpan(s.Line, s.Line, s.From, s.To, s.From, s.To, s.From))],
            instructionOffsets: [.. Enumerable.Range(0, count)],
            codeSize: count);
    }

    public static SimpleHook Hook(string name, int index = 0, IndexBase indexBase = IndexBase.Original, int order = 0) =>
        CorpusGame.Simple(name, CorpusGame.Heal, index) with { IndexBase = indexBase, Order = order };

    public static ModifyHook Modify(string name, int index, int remove, params InstructionData[] instructions) =>
        new(HookId.From(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, name), name, name, null, null, CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, "hash", false, null, null, 0, null)
        {
            InjectionIndex = index,
            IndexBase = IndexBase.Original,
            RemoveCount = remove,
            Instructions = [.. instructions],
        };

    public static ListedInstruction Instruction(int index, string opCode = "nop", string operand = "") => new(index, index, opCode, operand, false, null);

    /// <summary>
    /// A preview of <paramref name="count"/> rows, of which the ranges given are inserted by an earlier hook; all of those hooks are applied.
    /// </summary>
    public static MethodPreview Preview(int count, PreviewedOwnHook? own = null, params (HookDefinition Hook, int From, int To)[] inserted)
    {
        var rows = ImmutableArray.CreateBuilder<PreviewRow>(count);
        var game = 0;
        for (var i = 0; i < count; i++)
        {
            var hook = inserted.Where(range => range.From <= i && i < range.To).Select(static range => range.Hook).FirstOrDefault();
            rows.Add(new PreviewRow(Instruction(i, "ldarg.0", i.ToString(CultureInfo.InvariantCulture)), hook is null ? game++ : null, hook?.Id));
        }

        ImmutableArray<PreviewedHook> earlier = [.. inserted.Select(static range => range.Hook).Distinct().Select(static hook => new PreviewedHook(hook.Id, HookOutcome.Applied, null))];

        return new MethodPreview(rows.ToImmutable(), game, earlier, own, inserted.Length > 0, null);
    }

    public static PreviewedOwnHook Own(params ListedInstruction[] inserted) => new(HookOutcome.Applied, null, [.. inserted]);
}
