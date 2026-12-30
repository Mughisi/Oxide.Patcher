using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Text;

/// <summary>
/// Puts the hooks of a method into its decompiled code: which lines are of which hook, a header in front of each hook's lines, and lines for what the code does not have
/// (the hook that is shown, and a flagged one where its place is certain). Where the statements the shown hook changes are known, those are struck and its block holds
/// what they read as with it. Where the code has no statement to put the shown hook at, but what it adds is known, its blocks hold that.
/// </summary>
public static class CodeLayout
{
    private const string _inside = " · inside the statement below";

    /// <summary>
    /// The lines to show.
    /// </summary>
    /// <param name="code">The decompiled code: of the method with the earlier hooks, or of the game's method.</param>
    /// <param name="preview">The method with the earlier hooks, whose rows are the instructions of <paramref name="code"/>; null when the code is the game's.</param>
    /// <param name="own">The hook that is shown; null in a view of the method.</param>
    /// <param name="ownRow">The instruction of <paramref name="code"/> the shown hook goes in front of; null when it has no place.</param>
    /// <param name="hooks">The hooks of the method in the order they apply, which numbers them.</param>
    /// <param name="scope">What the method has in scope, for the names in the lines drawn for a hook.</param>
    /// <param name="change">
    /// The statements the shown hook changes, which are drawn in place of the description of the hook: the old lines struck, and the new ones behind them, with the
    /// same numbers as far as there are old ones. Null draws the description.
    /// </param>
    /// <param name="added">
    /// The lines the shown hook adds (<see cref="StatementChange.Added"/>), each block drawn where it stands; only for a hook whose instruction has no statement.
    /// </param>
    /// <returns>Every line of the code, in order, with the headers and the drawn lines between them.</returns>
    public static ImmutableArray<CodeLine> Of(
        DecompiledMethod code,
        MethodPreview? preview,
        HookDefinition? own,
        int? ownRow,
        IReadOnlyList<HookDefinition> hooks,
        ImmutableArray<ScopeSymbol> scope = default,
        ChangedStatements? change = null,
        ImmutableArray<AddedLines> added = default)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(hooks);

        var text = code.Text.Split('\n');
        var unit = text.Any(static line => line.StartsWith('\t')) ? "\t" : HookCodeText.IndentUnit;
        var owners = Owners(code, preview, text);
        var drawn = new Dictionary<int, List<CodeLine>>();
        var stop = own is null ? -1 : IndexOf(hooks, own.Id);
        stop = stop < 0 ? hooks.Count : stop;

        for (var i = 0; i < stop; i++)
        {
            if (hooks[i] is { Flagged: true, Disabled: false } flagged && FlaggedRow(preview, hooks, i, stop) is { } row)
            {
                Draw(code, row, flagged, i + 1, false);
            }
        }

        if (own is not null && change is not null)
        {
            DrawChange(own, change);
        }
        else if (own is not null && !added.IsDefaultOrEmpty)
        {
            DrawAdded(own, added);
        }
        else if (own is not null && ownRow is { } place)
        {
            Draw(code, place, own, 0, true);
        }

        var lines = ImmutableArray.CreateBuilder<CodeLine>(text.Length);
        HookId? running = null;
        for (var i = 0; i < text.Length; i++)
        {
            var number = i + 1;
            if (drawn.TryGetValue(number, out var block))
            {
                lines.AddRange(block);

                // What follows of an earlier hook's lines gets its header again.
                running = null;
            }

            var struck = change is not null && own is not null && IsStruck(change, number);
            if (owners[i] is not { } owner)
            {
                running = null;
                lines.Add(new CodeLine(CodeLineKind.Game, text[i], number, number, null, null, false) { IsStruck = struck });
                continue;
            }

            // The code of a preview that is being made again can still have a hook that was deleted since: its lines are not shown.
            if (IndexOf(hooks, owner) < 0)
            {
                running = null;
                continue;
            }

            if (running != owner)
            {
                running = owner;
                var count = 1;
                while (i + count < text.Length && owners[i + count] == owner)
                {
                    count++;
                }

                lines.Add(Header(hooks, owner, IndexOf(hooks, owner) + 1, count));
            }

            lines.Add(new CodeLine(CodeLineKind.EarlierHook, text[i], number, number, owner, null, false) { IsStruck = struck });
        }

        // A change that reaches the end of the code.
        if (drawn.TryGetValue(text.Length + 1, out var after))
        {
            lines.AddRange(after);
        }

        return lines.ToImmutable();

        bool IsStruck(ChangedStatements changed, int number) =>
            number >= changed.FirstLine && number < changed.FirstLine + changed.Struck && !StatementChange.IsRemark(text[number - 1]);

        // The block of the shown hook where what it changes is known: behind the lines it changes, or where it only adds, in front of the line they go before.
        void DrawChange(HookDefinition hook, ChangedStatements changed)
        {
            var (first, struck, added) = (changed.FirstLine, changed.Struck, changed.Added);
            var detail = struck switch
            {
                0 => "this hook · " + Count(added.Length),
                1 => string.Create(CultureInfo.InvariantCulture, $"this hook · changes line {first}"),
                _ => string.Create(CultureInfo.InvariantCulture, $"this hook · changes lines {first}\u2013{first + struck - 1}"),
            };
            List<CodeLine> block = [new CodeLine(CodeLineKind.HookHeader, hook.Name, null, null, hook.Id, detail, hook.Flagged) { IsOwn = true }];

            var numbers = NumbersOf(added, [.. Enumerable.Range(first, struck).Where(number => IsStruck(changed, number))], text);
            for (var i = 0; i < added.Length; i++)
            {
                block.Add(new CodeLine(CodeLineKind.OwnHook, added[i], null, numbers[i], hook.Id, null, hook.Flagged) { IsOwn = true });
            }

            var before = first + struck;
            if (!drawn.TryGetValue(before, out var list))
            {
                drawn[before] = list = [];
            }

            list.InsertRange(0, block);
        }

        // The shown hook's blocks as the method with it has them, each in front of its line.
        void DrawAdded(HookDefinition hook, ImmutableArray<AddedLines> blocks)
        {
            foreach (var (before, lines) in blocks)
            {
                if (!drawn.TryGetValue(before, out var list))
                {
                    drawn[before] = list = [];
                }

                list.Add(new CodeLine(CodeLineKind.HookHeader, hook.Name, null, null, hook.Id, "this hook · " + Count(lines.Length), hook.Flagged) { IsOwn = true });
                list.AddRange(lines.Select(line => new CodeLine(CodeLineKind.OwnHook, line, null, null, hook.Id, null, hook.Flagged) { IsOwn = true }));
            }
        }

        // The header and lines of a hook that is not in the code, in front of the statement of an instruction.
        void Draw(DecompiledMethod method, int row, HookDefinition hook, int position, bool isOwn)
        {
            var mapping = method.MapInstruction(row);
            if (mapping.Statement is not { } statement || statement.StartLine < 1 || statement.StartLine > text.Length)
            {
                return;
            }

            var target = text[statement.StartLine - 1];
            var indent = target[..(target.Length - target.TrimStart().Length)];
            if (target.TrimStart().StartsWith('}'))
            {
                indent += unit;
            }

            var code = HookCodeText.Of(hook, scope);
            var header = isOwn
                ? new CodeLine(CodeLineKind.HookHeader, hook.Name, null, null, hook.Id, "this hook · " + Count(code.Length), hook.Flagged) { IsOwn = true }
                : Header(hooks, hook.Id, position, code.Length);
            if (!mapping.IsEntry)
            {
                header = header with { Detail = header.Detail + _inside };
            }

            if (!drawn.TryGetValue(statement.StartLine, out var list))
            {
                drawn[statement.StartLine] = list = [];
            }

            list.Add(header);
            foreach (var line in code)
            {
                var depth = 0;
                while (line.AsSpan(depth * HookCodeText.IndentUnit.Length).StartsWith(HookCodeText.IndentUnit))
                {
                    depth++;
                }

                var indented = indent + string.Concat(Enumerable.Repeat(unit, depth)) + line[(depth * HookCodeText.IndentUnit.Length)..];
                list.Add(new CodeLine(isOwn ? CodeLineKind.OwnHook : CodeLineKind.EarlierHook, indented, null, null, hook.Id, null, header.IsFlagged) { IsOwn = isOwn });
            }
        }
    }

    /// <summary>
    /// The lines of the code of a method that has the shown hook in it, as they are, with those that are the hook's marked (<see cref="CodeLineKind.OwnHook"/>): those
    /// that are certainly its own, by the same rule as the lines of an earlier hook, and those of the statements it changes. Nothing is drawn in between.
    /// </summary>
    /// <param name="code">The decompiled code.</param>
    /// <param name="preview">The method with the hook, whose rows are the instructions of <paramref name="code"/>.</param>
    /// <param name="hook">The hook.</param>
    /// <param name="changed">The numbers of the lines that read as they do because of the hook (<see cref="ChangedStatements.AddedAt"/>).</param>
    /// <returns>One line for each line of the code.</returns>
    public static ImmutableArray<CodeLine> Marked(DecompiledMethod code, MethodPreview preview, HookId hook, ImmutableArray<int> changed)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(preview);

        var text = code.Text.Split('\n');
        var owners = Owners(code, preview, text);

        return
        [
            .. text.Select((line, i) => owners[i] == hook || changed.Contains(i + 1)
                ? new CodeLine(CodeLineKind.OwnHook, line, i + 1, i + 1, hook, null, false) { IsOwn = true }
                : new CodeLine(CodeLineKind.Game, line, i + 1, i + 1, null, null, false)),
        ];
    }

    private static CodeLine Header(IReadOnlyList<HookDefinition> hooks, HookId id, int position, int count)
    {
        var hook = hooks.FirstOrDefault(candidate => candidate.Id == id);
        var flagged = hook is { Flagged: true };
        var detail = string.Create(CultureInfo.InvariantCulture, $"hook {position}{(flagged ? ", flagged: proposed position" : string.Empty)} · {Count(count)}");

        return new CodeLine(CodeLineKind.HookHeader, hook?.Name ?? id.Value, null, null, id, detail, flagged);
    }

    // The number each new line has: that of the struck line it stands for, or none. They are paired in order, lines that read the same first; with more new lines than struck
    // ones the most alike go together (of equals the later new line), with fewer the numbers go from the first struck line on. A remark of the decompiler stands for no line.
    private static int?[] NumbersOf(ImmutableArray<string> added, int[] struck, string[] text)
    {
        var best = new int[added.Length + 1, struck.Length + 1];
        var extra = added.Count(static line => !StatementChange.IsRemark(line)) > struck.Length;
        int Paired(int i, int j) => StatementChange.IsRemark(added[i]) ? 0 : best[i + 1, j + 1] + Likeness(added[i], text[struck[j] - 1], extra);
        for (var i = added.Length - 1; i >= 0; i--)
        {
            for (var j = struck.Length - 1; j >= 0; j--)
            {
                best[i, j] = Math.Max(Math.Max(best[i + 1, j], best[i, j + 1]), Paired(i, j));
            }
        }

        var numbers = new int?[added.Length];
        for (var (i, j) = (0, 0); i < added.Length && j < struck.Length;)
        {
            if (best[i, j] == best[i + 1, j])
            {
                i++;
            }
            else if (best[i, j] == Paired(i, j))
            {
                numbers[i++] = struck[j++];
            }
            else
            {
                j++;
            }
        }

        return numbers;
    }

    // What a pair counts: more than any likeness, so that no struck line is left out to pair another better; lines that read the same more than any that do not; and,
    // where asked, what the two start and end with.
    private static int Likeness(string added, string struck, bool byLook)
    {
        const int pair = 100_000;
        var (first, second) = (added.Trim(), struck.Trim());
        if (first == second)
        {
            return pair + 10_000;
        }

        if (!byLook)
        {
            return pair;
        }

        var start = first.AsSpan().CommonPrefixLength(second);
        var end = 0;
        while (end < Math.Min(first.Length, second.Length) - start && first[^(end + 1)] == second[^(end + 1)])
        {
            end++;
        }

        return pair + Math.Min(start + end, 9_999);
    }

    private static string Count(int lines) => string.Create(CultureInfo.InvariantCulture, $"{lines} {(lines == 1 ? "line" : "lines")}");

    private static int IndexOf(IReadOnlyList<HookDefinition> hooks, HookId id)
    {
        for (var i = 0; i < hooks.Count; i++)
        {
            if (hooks[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// The hook each line of a code is certainly of; null for the game's own lines.
    /// </summary>
    /// <param name="code">The decompiled code.</param>
    /// <param name="preview">The method with the hooks, whose rows are the instructions of <paramref name="code"/>; null when the code is the game's.</param>
    /// <param name="text">The lines of <paramref name="code"/>.</param>
    // A line is of a hook when every instruction of its statement is; the braces of a block that is the hook's in every statement go with it. So does a block that holds
    // only a jump: the decompiler gives a "return;" of a hook no statement of its own, and counts its instruction to what follows.
    internal static HookId?[] Owners(DecompiledMethod code, MethodPreview? preview, string[] text)
    {
        var owners = new HookId?[text.Length];

        // Rows that are not the instructions of this code (the game's code shown beside a preview) say nothing about its lines.
        if (preview is null || preview.Rows.Length != code.InstructionCount || preview.Rows.All(static row => row.Hook is null))
        {
            return owners;
        }

        for (var i = 0; i < text.Length; i++)
        {
            owners[i] = Owner(code, preview, i + 1).Hook;
        }

        for (var i = 0; i < text.Length - 1; i++)
        {
            if (owners[i] is not { } owner || text[i + 1].Trim() != "{")
            {
                continue;
            }

            var close = ClosingBrace(text, i + 1);
            if (close < 0)
            {
                continue;
            }

            var statements = Enumerable.Range(i + 2, Math.Max(0, close - i - 2)).Select(j => Owner(code, preview, j + 1)).Where(static line => line.HasCode).ToList();
            var isHooks = statements.Count > 0
                ? statements.All(line => line.Hook == owner)
                : close > i + 2 && text.Skip(i + 2).Take(close - i - 2).All(static line => line.Trim() is "return;" or "break;" or "continue;");
            if (isHooks)
            {
                Array.Fill(owners, owner, i + 1, close - i);
            }
        }

        // A blank line between two lines of a hook is part of its block.
        for (var i = 1; i < text.Length - 1; i++)
        {
            if (owners[i] is null && text[i].AsSpan().IsWhiteSpace() && owners[i - 1] is { } before && owners[i + 1] == before)
            {
                owners[i] = before;
            }
        }

        return owners;
    }

    private static (bool HasCode, HookId? Hook) Owner(DecompiledMethod code, MethodPreview preview, int line)
    {
        var spans = code.Statements.Where(statement => statement.StartLine <= line && line <= statement.EndLine).ToList();
        if (spans.Count == 0)
        {
            return (false, null);
        }

        var height = spans.Min(static statement => statement.EndLine - statement.StartLine);
        HookId? owner = null;
        foreach (var statement in spans.Where(statement => statement.EndLine - statement.StartLine == height))
        {
            for (var i = statement.InstructionStart; i < statement.InstructionEnd; i++)
            {
                if (i < 0 || i >= preview.Rows.Length || preview.Rows[i].Hook is not { } hook || (owner is { } other && other != hook))
                {
                    return (true, null);
                }

                owner = hook;
            }
        }

        return (true, owner);
    }

    private static int ClosingBrace(string[] text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            var line = text[i].Trim();
            if (line == "{")
            {
                depth++;
            }
            else if (line is "}" or "};" && --depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    // Where a flagged hook would go, only when that is certain: a number of the game method always is; a number of the rows is when no hook between it and the shown
    // one changes the method, so that the rows still count what it counted.
    private static int? FlaggedRow(MethodPreview? preview, IReadOnlyList<HookDefinition> hooks, int position, int stop)
    {
        var hook = hooks[position];
        var (index, indexBase) = PositionOf(hook);
        if (indexBase == IndexBase.Original)
        {
            return preview is null ? index : HookPositions.RowOf(preview, index, IndexBase.Original).Row;
        }

        if (preview is { IsIncomplete: true })
        {
            return null;
        }

        // Without a preview the code is the game's, which has none of the hooks: one in front of the flagged hook counts as much as one behind it.
        for (var i = preview is null ? 0 : position + 1; i < stop; i++)
        {
            var other = hooks[i];
            var applied = preview is null
                ? i != position && !other.Flagged && !other.Disabled
                : preview.Earlier.Any(earlier => earlier.Id == other.Id && earlier.Outcome == HookOutcome.Applied);
            if (applied && other is not ModifyHook { RemoveCount: 0, Instructions.IsEmpty: true })
            {
                return null;
            }
        }

        return index >= 0 && (preview is null || index < preview.Rows.Length) ? index : null;
    }

    private static (int Index, IndexBase Base) PositionOf(HookDefinition hook) => hook switch
    {
        SimpleHook simple => (simple.InjectionIndex, simple.IndexBase),
        ModifyHook modify => (modify.InjectionIndex, modify.IndexBase),
        InitOxideHook initialize => (initialize.InjectionIndex, initialize.IndexBase),
        CSharpHook csharp => (csharp.InjectionIndex, IndexBase.Modified),
        _ => (-1, IndexBase.Modified),
    };
}
