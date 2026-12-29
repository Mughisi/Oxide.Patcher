using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Text;

/// <summary>
/// Compares a method decompiled with and without an IL hook, and says which statements the hook changes, only where that is certain: every line outside the answer reads
/// the same in both. Where the decompiler writes more than the hook's statements differently, the answer is the whole block, up to <see cref="BlockLimit"/> lines.
/// <c>using</c> lines are not compared, labels are compared by the instruction they name, and a decompiler remark counts only when it is new with the hook.
/// </summary>
internal static partial class StatementChange
{
    /// <summary>
    /// Why nothing is answered: the two texts are the same.
    /// </summary>
    public const string ReadsTheSame = "the method reads the same with this hook.";

    /// <summary>
    /// Why nothing is answered: the block that reads differently is longer than <see cref="BlockLimit"/>.
    /// </summary>
    public const string TooLarge = "the changed block is too large to show.";

    /// <summary>
    /// The most lines a block that reads differently may have on either side and still be shown.
    /// </summary>
    public const int BlockLimit = 15;

    /// <summary>
    /// Why nothing is answered: the difference cannot be told to be of the statements the hook changes.
    /// </summary>
    public const string NotMatched = "the changed statements cannot be matched with certainty.";

    /// <summary>
    /// The change.
    /// </summary>
    /// <param name="before">The method without the hook.</param>
    /// <param name="after">The method with it.</param>
    /// <param name="index">The instruction of <paramref name="before"/> the hook goes in front of.</param>
    /// <param name="removed">How many instructions it removes from there.</param>
    /// <param name="inserted">How many it inserts there.</param>
    /// <returns>The change, or why it cannot be told.</returns>
    public static (ChangedStatements? Change, string? Reason) Of(DecompiledMethod before, DecompiledMethod after, int index, int removed, int inserted)
    {
        var old = Body.Of(before, static line => line);
        var now = Body.Of(after, line => Label().Replace(line, label => There(label, before, after, index, removed, inserted)));

        // The statements with an instruction that goes or comes, and those that have the other instructions of these.
        var oldTouched = Statements(before, s => Overlaps(s, index, removed) || (removed == 0 && IsInside(s, index)));
        var nowTouched = Statements(after, s => Overlaps(s, index, inserted) || (inserted == 0 && IsInside(s, index)) || Shares(s, oldTouched, i => Old(i, index, removed, inserted)));
        oldTouched = [.. oldTouched.Union(Statements(before, s => Shares(s, nowTouched, i => New(i, index, removed, inserted))))];

        // The statements are shown in full. Where that takes in others that only read the same, what reads differently may still be told by itself: a statement that
        // is only added in the block of a condition leaves the condition as it is.
        var told = Tell(before, after, old, now, oldTouched, nowTouched, covered: true);
        if (told.Reason == NotMatched && Tell(before, after, old, now, oldTouched, nowTouched, covered: false) is { Change: { } alone })
        {
            told = (alone, null);
        }

        if (told.Reason == NotMatched)
        {
            told = Block(before, after, old, now);
        }

        // What the decompiler says only of the method with the hook is shown with it: the hook's instructions may be wrong.
        var remarks = NewRemarks(before, after);
        if (remarks.Length == 0)
        {
            return told;
        }

        return told.Change is { } change
            ? (change with { Added = [.. remarks.Select(static remark => remark.Line), .. change.Added], AddedAt = [.. remarks.Select(static remark => remark.Number), .. change.AddedAt] }, null)
            : (null, told.Reason + " With the hook the decompiler remarks: " + string.Join("; ", remarks.Select(static remark => remark.Line.Trim()[2..].TrimEnd('.'))) + ".");
    }

    /// <summary>
    /// Whether the method with a hook reads differently, the <c>using</c> lines and the decompiler's remarks aside, and also the names one of the two writes with more
    /// of their namespace (<see cref="Added"/>).
    /// </summary>
    /// <param name="before">The method without the hook.</param>
    /// <param name="after">The method with it.</param>
    /// <param name="index">The instruction of <paramref name="before"/> the hook goes in front of.</param>
    /// <param name="removed">How many instructions it removes from there.</param>
    /// <param name="inserted">How many it inserts there.</param>
    public static bool Differs(DecompiledMethod before, DecompiledMethod after, int index, int removed, int inserted)
    {
        var (old, now) = Bodies(before, after, index, removed, inserted);
        var alike = Alike(before, after, old, now, index, removed, inserted);

        return old.Lines.Length != now.Lines.Length || !Enumerable.Range(0, old.Lines.Length).All(line => alike(line, line));
    }

    /// <summary>
    /// The lines only the method with a hook has, where that is all that sets the two apart: every line without the hook is there with it too, in the same order. Each
    /// block of them has its braces in pairs. A line is there too where it stands for the same instructions and one of the two only writes a type with more of its
    /// namespace, as the decompiler does when a <c>using</c> line of the hook's makes a short name one that could be another; not for a hook that removes
    /// instructions.
    /// </summary>
    /// <param name="before">The method without the hook.</param>
    /// <param name="after">The method with it.</param>
    /// <param name="index">The instruction of <paramref name="before"/> the hook goes in front of.</param>
    /// <param name="removed">How many instructions it removes from there.</param>
    /// <param name="inserted">How many it inserts there.</param>
    /// <param name="beforeOwners">The hook each line of <paramref name="before"/> is of; empty when that is not told.</param>
    /// <param name="afterOwners">The same of <paramref name="after"/>: of lines that read alike, a hook's line goes with that hook's.</param>
    /// <returns>The blocks in the order they stand; none where a line is reworded or gone, or none is added.</returns>
    public static ImmutableArray<AddedLines> Added(
        DecompiledMethod before,
        DecompiledMethod after,
        int index,
        int removed,
        int inserted,
        IReadOnlyList<HookId?>? beforeOwners = null,
        IReadOnlyList<HookId?>? afterOwners = null)
    {
        var (old, now) = Bodies(before, after, index, removed, inserted);
        if (Embed(old, now, Alike(before, after, old, now, index, removed, inserted), beforeOwners, afterOwners) is not { } added || !KeepBracesTogether(now.Lines, added))
        {
            return [];
        }

        var blocks = ImmutableArray.CreateBuilder<AddedLines>();
        var block = new List<string>();
        for (var (i, matched) = (0, 0); i <= now.Lines.Length; i++)
        {
            if (i < now.Lines.Length && added[i])
            {
                // A label that is only there with the hook keeps its own name.
                block.Add(now.Lines[i].Replace(_onlyWithTheHook, string.Empty, StringComparison.Ordinal));
                continue;
            }

            // The blank lines the decompiler puts around what it adds say nothing.
            var first = block.FindIndex(static line => !string.IsNullOrWhiteSpace(line));
            if (first >= 0)
            {
                var last = block.FindLastIndex(static line => !string.IsNullOrWhiteSpace(line));
                blocks.Add(new AddedLines(matched < old.Lines.Length ? old.Numbers[matched] : before.LineCount + 1, [.. block.GetRange(first, last - first + 1)]));
            }

            block.Clear();
            matched++;
        }

        var remarks = NewRemarks(before, after);
        if (blocks.Count > 0 && remarks.Length > 0)
        {
            blocks[0] = blocks[0] with { Lines = [.. remarks.Select(static remark => remark.Line), .. blocks[0].Lines] };
        }

        return blocks.ToImmutable();
    }

    private static (Body Old, Body Now) Bodies(DecompiledMethod before, DecompiledMethod after, int index, int removed, int inserted) =>
        (Body.Of(before, static line => line), Body.Of(after, line => Label().Replace(line, label => There(label, before, after, index, removed, inserted))));

    // Whether a line of the method without the hook and one of the method with it, each given by its place among the compared lines, are the same line. Where they
    // read differently, they must stand for the same instructions: the names in them are then of the same members and types.
    private static Func<int, int, bool> Alike(DecompiledMethod before, DecompiledMethod after, Body old, Body now, int index, int removed, int inserted)
    {
        if (removed > 0)
        {
            return (i, j) => old.Lines[i] == now.Lines[j];
        }

        var without = new Side(before, old, instruction => New(instruction, index, removed, inserted));
        var with = new Side(after, now, static instruction => instruction);

        return (i, j) => old.Lines[i] == now.Lines[j]
            || (IsIndentedAlike(old.Lines[i], now.Lines[j])
                && without.Instructions(i) is { Length: > 0 } instructions && instructions.AsSpan().SequenceEqual(with.Instructions(j))
                && without.Words(i) is { } first && with.Words(j) is { } second && IsSameButForNamespaces(first, second, without.Imports, with.Imports));
    }

    private static bool IsIndentedAlike(string first, string second) =>
        first.AsSpan(0, first.Length - first.AsSpan().TrimStart().Length).SequenceEqual(second.AsSpan(0, second.Length - second.AsSpan().TrimStart().Length));

    [GeneratedRegex(@"^using ([\p{L}_][\p{L}\p{Nd}_.]*);$")]
    private static partial Regex Import();

    // Whether two lines are the same words, but that one of them writes names with a namespace in front that the other leaves to a "using" line of its code. A
    // string or a comment is one word, so nothing inside one is taken for a name.
    private static bool IsSameButForNamespaces(string[] a, string[] b, HashSet<string> firstImports, HashSet<string> secondImports)
    {
        var (i, j) = (0, 0);
        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j])
            {
                (i, j) = (i + 1, j + 1);
            }
            else if (!PassNamespace(b, ref j, a, i, firstImports) && !PassNamespace(a, ref i, b, j, secondImports))
            {
                return false;
            }
        }

        return i == a.Length && j == b.Length;
    }

    // Moves past a namespace in the longer line that stands in front of the name the shorter line has here; false where there is none.
    private static bool PassNamespace(string[] longer, ref int at, string[] shorter, int name, HashSet<string> imports)
    {
        // A name behind one of these is a member of what stands there: no namespace goes in front of it.
        if ((name > 0 && shorter[name - 1] is "." or "?." or "->" or "::") || !IsName(shorter[name]))
        {
            return false;
        }

        var said = string.Empty;
        for (var k = at; k + 2 < longer.Length && IsName(longer[k]) && longer[k + 1] == "."; k += 2)
        {
            said = said.Length == 0 ? longer[k] : said + "." + longer[k];
            if (longer[k + 2] == shorter[name] && imports.Contains(said))
            {
                at = k + 2;

                return true;
            }
        }

        return false;
    }

    private static bool IsName(string word) => char.IsLetter(word[0]) || word[0] is '_' or '@' && word.Length > 1 && word[1] != '"';

    // The words of a line without the space between them; null where they cannot be told for certain: a string or a comment that does not end on the line, and
    // strings that can have others inside them.
    private static string[]? WordsOf(string line)
    {
        if (line.Contains("$\"", StringComparison.Ordinal) || line.Contains("$@", StringComparison.Ordinal) || line.Contains("\"\"\"", StringComparison.Ordinal))
        {
            return null;
        }

        string[] words = [.. Word().Matches(line).Select(static match => match.Value).Where(static word => !char.IsWhiteSpace(word[0]))];

        return words.Any(static word => word is "\"" or "'" or "/*") ? null : words;
    }

    // Operators of more than one character are one word: "a++ + b" is not "a + ++b".
    [GeneratedRegex(@"//.*|/\*.*?\*/|/\*|@""(""""|[^""])*""|""(\\.|[^""\\])*""|'(\\.|[^'\\])*'|@?[\p{L}_][\p{L}\p{Nd}_]*|\p{Nd}[\p{L}\p{Nd}_]*|\s+|"
        + @">>>=|<<=|>>=|>>>|\?\?=|\+\+|--|&&|\|\||==|!=|<=|>=|\+=|-=|\*=|/=|%=|&=|\|=|\^=|<<|>>|\?\?|\?\.|=>|->|::|\.\.|.")]
    private static partial Regex Word();

    // Whether each line starts inside a "/* ... */" comment of a line before it.
    private static bool[] Commented(string[] lines)
    {
        var commented = new bool[lines.Length];
        var open = false;
        for (var i = 0; i < lines.Length; i++)
        {
            commented[i] = open;
            var from = open ? lines[i].IndexOf("*/", StringComparison.Ordinal) : 0;
            if (from >= 0 && (open || lines[i].Contains("/*", StringComparison.Ordinal)))
            {
                open = Word().Matches(lines[i], open ? from + 2 : 0).Any(static match => match.Value == "/*");
            }
        }

        return commented;
    }

    // Which lines of the second are added, with every line of the first found again in it, in order; null where one is not. Of the ways to find them, the one that
    // finds the most lines with the same hook as before, then the most that read the very same, then with the fewest blocks of added lines, and of equals the one
    // that finds each line first.
    private static bool[]? Embed(Body old, Body now, Func<int, int, bool> alike, IReadOnlyList<HookId?>? oldOwners, IReadOnlyList<HookId?>? nowOwners)
    {
        const int never = int.MaxValue / 2;
        const int anotherHook = 1_000_000;
        const int otherwiseWritten = 1_000;
        var (n, m) = (old.Lines.Length, now.Lines.Length);
        if (m <= n)
        {
            return null;
        }

        // Lines of the same hook that read the very same at the start and at the end are found as they stand: the table is only of what is between them.
        var head = 0;
        while (head < n && IsThere(head, head))
        {
            head++;
        }

        var tail = 0;
        while (tail < n - head && IsThere(n - 1 - tail, m - 1 - tail))
        {
            tail++;
        }

        var (rows, columns) = (n - head - tail, m - head - tail);

        // The cost of the rest from the i-th line of the first and the j-th of the second there, after an added line (0 and 1: not and so), and, at 2, of finding
        // the i-th as the j-th.
        var cost = new int[rows + 1, columns + 1, 3];
        for (var i = rows; i >= 0; i--)
        {
            for (var j = columns; j >= 0; j--)
            {
                var match = i < rows && j < columns && alike(head + i, head + j)
                    ? Math.Min(never, cost[i + 1, j + 1, 0] + (old.Lines[head + i] == now.Lines[head + j] ? 0 : otherwiseWritten)
                        + (IsOfOneHook(head + i, head + j) ? 0 : anotherHook))
                    : never;
                cost[i, j, 2] = match;
                for (var open = 0; open < 2; open++)
                {
                    cost[i, j, open] = j == columns ? (i == rows ? 0 : never) : Math.Min(match, Add(i, j, open));
                }
            }
        }

        if (cost[0, 0, 0] >= never)
        {
            return null;
        }

        var added = new bool[m];
        for (var (i, j, open) = (0, 0, 0); j < columns;)
        {
            if (cost[i, j, 2] <= Add(i, j, open))
            {
                (i, j, open) = (i + 1, j + 1, 0);
            }
            else
            {
                added[head + j] = true;
                (j, open) = (j + 1, 1);
            }
        }

        FindFirst(added);

        return added;

        int Add(int i, int j, int open) => Math.Min(never, cost[i, j + 1, 1] + (open == 0 ? 1 : 0));

        bool IsThere(int i, int j) => old.Lines[i] == now.Lines[j] && IsOfOneHook(i, j);

        bool IsOfOneHook(int i, int j) => Owner(oldOwners, old.Numbers[i]) == Owner(nowOwners, now.Numbers[j]);

        // The lines at the end were found last: where a line reads as one of them that stands in front of it, of the same hook, that one is found instead.
        void FindFirst(bool[] added)
        {
            for (var start = 0; start < m; start++)
            {
                if (!added[start])
                {
                    continue;
                }

                var end = start;
                while (end < m && added[end])
                {
                    end++;
                }

                while (end < m && !added[end] && now.Lines[start] == now.Lines[end] && Owner(nowOwners, now.Numbers[start]) == Owner(nowOwners, now.Numbers[end]))
                {
                    (added[start], added[end]) = (false, true);
                    (start, end) = (start + 1, end + 1);
                }

                start = end - 1;
            }
        }

        static HookId? Owner(IReadOnlyList<HookId?>? owners, int number) => owners is not null && number <= owners.Count ? owners[number - 1] : null;
    }

    // Lines that read alike at both ends of a block can be told added at either: each block is moved to where its braces are in pairs; false where one has no such place.
    private static bool KeepBracesTogether(string[] lines, bool[] added)
    {
        for (var start = 0; start < added.Length; start++)
        {
            if (!added[start] || (start > 0 && added[start - 1]))
            {
                continue;
            }

            var end = start;
            while (end < added.Length && added[end])
            {
                end++;
            }

            if (IsWhole(lines, start, lines.Length - end))
            {
                continue;
            }

            if (!Move(start, end, -1) && !Move(start, end, 1))
            {
                return false;
            }
        }

        return true;

        // One line at a time, up (-1) or down (1), for as long as the line that joins the block reads as the one that leaves it.
        bool Move(int start, int end, int by)
        {
            var (from, to) = (start, end);
            while (true)
            {
                var (joins, leaves) = by < 0 ? (from - 1, to - 1) : (to, from);
                if (joins < 0 || joins >= lines.Length || added[joins] || lines[joins] != lines[leaves])
                {
                    break;
                }

                (added[joins], added[leaves]) = (true, false);
                (from, to) = (from + by, to + by);
                if (IsWhole(lines, from, lines.Length - to))
                {
                    return true;
                }
            }

            // Back to where it was.
            for (var i = Math.Min(from, start); i < Math.Max(to, end); i++)
            {
                added[i] = i >= start && i < end;
            }

            return false;
        }
    }

    /// <summary>
    /// Whether a line of decompiled code is a remark of the decompiler about an instruction.
    /// </summary>
    public static bool IsRemark(string line) => line.TrimStart().StartsWith("//IL_", StringComparison.Ordinal);

    // The remarks of the method with the hook that it does not have without it, whatever instruction each is about.
    private static ImmutableArray<(string Line, int Number)> NewRemarks(DecompiledMethod before, DecompiledMethod after)
    {
        static string Said(string remark) => remark[(remark.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();

        var had = before.Text.Split('\n').Where(IsRemark).Select(Said).ToList();

        return [.. after.Text.Split('\n').Select(static (line, i) => (Line: line, Number: i + 1)).Where(each => IsRemark(each.Line) && !had.Remove(Said(each.Line)))];
    }

    // Everything that reads differently as one block, for where the statements cannot be matched one to one.
    private static (ChangedStatements? Change, string? Reason) Block(DecompiledMethod before, DecompiledMethod after, Body old, Body now)
    {
        var (head, tail) = Common(old.Lines, now.Lines);

        // Until it cuts through no statement and no braces on either side; both sides grow together, by lines they have in common.
        while (Widen(before, old, ref head, ref tail) | Widen(after, now, ref head, ref tail))
        {
        }

        return old.Lines.Length - head - tail > BlockLimit || now.Lines.Length - head - tail > BlockLimit
            ? (null, TooLarge)
            : (Change(before, old, now, head, tail) with { IsBlock = true }, null);
    }

    // Takes in what the block cuts through on one side; false when that is nothing.
    private static bool Widen(DecompiledMethod code, Body body, ref int head, ref int tail)
    {
        var (lines, headWas, tailWas) = (body.Lines, head, tail);
        var (depth, closesMore) = (0, false);
        for (var i = head; i < lines.Length - tail; i++)
        {
            depth += Brace(lines[i]);
            closesMore |= depth < 0;
        }

        // Nor does it start or end in the middle of what belongs together: a brace with what opens it, an "else" with its "if".
        var empty = head >= lines.Length - tail;
        if (head > 0 && (closesMore || (!empty && lines[head].Trim() is var first && (first is "{" or "else" or "finally" || first.StartsWith("else ", StringComparison.Ordinal)
            || first.StartsWith("catch", StringComparison.Ordinal)))))
        {
            head--;
        }

        if (tail > 0 && (depth > 0 || (!empty && lines[^(tail + 1)].Trim() is "else" or "try" or "finally" or "do")))
        {
            tail--;
        }

        foreach (var statement in code.Statements)
        {
            var (from, to) = body.Range(statement);
            if (from < lines.Length - tail && to > head)
            {
                head = Math.Min(head, from);
                tail = Math.Min(tail, lines.Length - to);
            }
        }

        return head != headWas || tail != tailWas;
    }

    private static (ChangedStatements? Change, string? Reason) Tell(
        DecompiledMethod before, DecompiledMethod after, Body oldBody, Body nowBody, List<StatementSpan> oldTouched, List<StatementSpan> nowTouched, bool covered)
    {
        var (old, now) = (oldBody.Lines, nowBody.Lines);
        var (head, tail) = Common(old, now);

        if (head + tail == old.Length && old.Length == now.Length)
        {
            return (null, ReadsTheSame);
        }

        // Both blocks grow together: what is around them reads the same.
        foreach (var statement in covered ? oldTouched : [])
        {
            Cover(statement, oldBody, ref head, ref tail);
        }

        foreach (var statement in covered ? nowTouched : [])
        {
            Cover(statement, nowBody, ref head, ref tail);
        }

        // A block that opens takes its closing brace along.
        while (tail > 0 && (Depth(old, head, tail) > 0 || Depth(now, head, tail) > 0))
        {
            tail--;
        }

        // Added lines alone can be told apart from their neighbours in more than one way; take the one whose braces belong together.
        if (old.Length - head - tail == 0)
        {
            while (head > 0 && !IsWhole(now, head, tail) && now[head - 1] == now[^(tail + 1)])
            {
                head--;
                tail++;
            }
        }

        if (!IsWhole(old, head, tail) || !IsWhole(now, head, tail) || !IsOfTheChange(before, oldTouched, oldBody, head, tail)
            || !IsOfTheChange(after, nowTouched, nowBody, head, tail))
        {
            return (null, NotMatched);
        }

        return (Change(before, oldBody, nowBody, head, tail), null);
    }

    // How many lines the two have in common at the start and at the end.
    private static (int Head, int Tail) Common(string[] old, string[] now)
    {
        var head = 0;
        while (head < old.Length && head < now.Length && old[head] == now[head])
        {
            head++;
        }

        var tail = 0;
        while (tail < old.Length - head && tail < now.Length - head && old[^(tail + 1)] == now[^(tail + 1)])
        {
            tail++;
        }

        return (head, tail);
    }

    // What is between the lines in common, in lines of the whole text, where the remarks that were left out are again.
    private static ChangedStatements Change(DecompiledMethod before, Body old, Body now, int head, int tail)
    {
        var struck = old.Lines.Length - head - tail;
        var first = head < old.Lines.Length ? old.Numbers[head] : before.LineCount + 1;

        // A label that is only there with the hook has no name in the method without it: it keeps its own.
        var added = now.Lines[head..^tail].Select(static line => line.Replace(_onlyWithTheHook, string.Empty, StringComparison.Ordinal));

        return new ChangedStatements(first, struck == 0 ? 0 : old.Numbers[head + struck - 1] - first + 1, [.. added]) { AddedAt = [.. now.Numbers[head..^tail]] };
    }

    // Behind a label that names an instruction only the method with the hook has: nothing in C# code reads so, so no label of the other can equal it.
    private const string _onlyWithTheHook = "§";

    // A label of the method with the hook as the method without it names the same instruction; marked where that instruction is not in it.
    private static string There(Match label, DecompiledMethod before, DecompiledMethod after, int index, int removed, int inserted)
    {
        var offset = int.Parse(label.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var at = after.InstructionIndexOf(offset) is { } instruction ? Old(instruction, index, removed, inserted) : -1;

        return at >= 0 && before.IlOffsetOf(at) is { } there ? string.Create(CultureInfo.InvariantCulture, $"IL_{there:x4}") : label.Value + _onlyWithTheHook;
    }

    [GeneratedRegex(@"IL_([0-9a-f]{4,})")]
    private static partial Regex Label();

    // The position in the other body of an instruction that is in both; -1 for one that is inserted or removed.
    private static int Old(int after, int index, int removed, int inserted) =>
        after < index ? after : after < index + inserted ? -1 : after - inserted + removed;

    private static int New(int before, int index, int removed, int inserted) =>
        before < index ? before : before < index + removed ? -1 : before - removed + inserted;

    private static bool Overlaps(StatementSpan statement, int from, int count) =>
        count > 0 && statement.InstructionStart < from + count && from < statement.InstructionEnd;

    // In front of its own first instruction is in front of the statement, also where its range starts with the jump of the one before.
    private static bool IsInside(StatementSpan statement, int index) =>
        statement.InstructionStart < index && index < statement.InstructionEnd && statement.EntryInstruction != index;

    private static List<StatementSpan> Statements(DecompiledMethod code, Func<StatementSpan, bool> which)
    {
        var lines = code.Text.Split('\n');

        // A statement on a brace (the return at the end) has no line of its own to strike.
        return [.. code.Statements.Where(statement => which(statement) && !IsStructure(lines[statement.StartLine - 1]))];
    }

    private static bool Shares(StatementSpan statement, List<StatementSpan> others, Func<int, int> there)
    {
        for (var i = statement.InstructionStart; i < statement.InstructionEnd; i++)
        {
            var at = there(i);
            if (at >= 0 && others.Any(other => other.InstructionStart <= at && at < other.InstructionEnd))
            {
                return true;
            }
        }

        return false;
    }

    private static void Cover(StatementSpan statement, Body body, ref int head, ref int tail)
    {
        var (from, to) = body.Range(statement);
        head = Math.Min(head, from);
        tail = Math.Min(tail, body.Lines.Length - to);
    }

    private static int Depth(string[] lines, int head, int tail)
    {
        var depth = 0;
        for (var i = head; i < lines.Length - tail; i++)
        {
            depth += Brace(lines[i]);
        }

        return depth;
    }

    // Whether every brace in the block has its other half in it, in order.
    private static bool IsWhole(string[] lines, int head, int tail)
    {
        var depth = 0;
        for (var i = head; i < lines.Length - tail; i++)
        {
            depth += Brace(lines[i]);
            if (depth < 0)
            {
                return false;
            }
        }

        return depth == 0;
    }

    // What a line opens or closes; the decompiler puts every brace on its own line, with what follows a closing one ("});", "},").
    private static int Brace(string line)
    {
        var code = line.AsSpan().Trim();

        return code is "{" ? 1 : code.StartsWith('}') ? -1 : 0;
    }

    // Every statement on a line of the block is one the hook changes. A bare jump goes with the condition it stands in.
    private static bool IsOfTheChange(DecompiledMethod code, List<StatementSpan> touched, Body body, int head, int tail)
    {
        for (var i = head; i < body.Lines.Length - tail; i++)
        {
            var line = body.Numbers[i];
            if (!IsStructure(body.Lines[i])
                && body.Lines[i].Trim() is not ("return;" or "break;" or "continue;")
                && code.Statements.Any(s => s.StartLine <= line && line <= s.EndLine)
                && !touched.Exists(s => s.StartLine <= line && line <= s.EndLine))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsStructure(string line) => line.Trim() is "" or "{" or "}" or "};" or "else" or "try" or "finally";

    // What one of the two methods says about its compared lines, worked out once for each line that is asked about.
    private sealed class Side(DecompiledMethod code, Body body, Func<int, int> there)
    {
        private readonly int[]?[] _instructions = new int[]?[body.Lines.Length];
        private readonly string[]?[] _words = new string[]?[body.Lines.Length];
        private readonly bool[] _isRead = new bool[body.Lines.Length];
        private readonly bool[] _isCommented = Commented(body.Lines);

        public HashSet<string> Imports { get; } =
            [.. code.Text.Split('\n').Select(static line => Import().Match(line)).Where(static match => match.Success).Select(static match => match.Groups[1].Value)];

        // The instructions of the statements on the line, as the method with the hook counts them.
        public int[] Instructions(int line)
        {
            var number = body.Numbers[line];

            return _instructions[line] ??=
            [
                .. code.Statements.Where(statement => statement.StartLine <= number && number <= statement.EndLine)
                    .SelectMany(static statement => Enumerable.Range(statement.InstructionStart, statement.InstructionEnd - statement.InstructionStart))
                    .Select(there).Distinct().Order(),
            ];
        }

        public string[]? Words(int line)
        {
            if (!_isRead[line])
            {
                _isRead[line] = true;
                _words[line] = _isCommented[line] ? null : WordsOf(body.Lines[line]);
            }

            return _words[line];
        }
    }

    // The lines that are compared, each with its number in the whole text: without the "using" lines, which a hook may add to, and without the decompiler's remarks
    // ("//IL_0004: ..."), which name places that move.
    private sealed record Body(string[] Lines, int[] Numbers)
    {
        public static Body Of(DecompiledMethod code, Func<string, string> read)
        {
            var text = code.Text.Split('\n');
            var start = 0;
            while (start < text.Length && (text[start].Length == 0 || (text[start].StartsWith("using ", StringComparison.Ordinal) && text[start].EndsWith(';'))))
            {
                start++;
            }

            var kept = Enumerable.Range(start, text.Length - start).Where(i => !IsRemark(text[i])).ToArray();

            return new Body([.. kept.Select(i => read(text[i]))], [.. kept.Select(static i => i + 1)]);
        }

        /// <summary>
        /// The first of the statement's lines among these, and the one behind the last.
        /// </summary>
        public (int From, int To) Range(StatementSpan statement) =>
            (Numbers.Count(number => number < statement.StartLine), Numbers.Count(number => number <= statement.EndLine));
    }
}
