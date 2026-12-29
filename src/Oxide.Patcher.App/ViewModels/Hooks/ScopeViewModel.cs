using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.App.ViewModels.Hooks;

/// <summary>
/// What is in scope at a position of a method: <c>this</c>, the parameters and the locals, with the names the decompiled code gives them. A local is not available in
/// front of the first instruction that sets it, nor outside the block that declares it; a local the code shows under several names is available only under the name that was
/// set last. "In front of" and "last" are by the order of the instructions, not by the paths through them.
/// </summary>
/// <remarks>Not thread-safe: used from the UI thread.</remarks>
public sealed partial class ScopeViewModel : ObservableObject
{
    private const string _noCode = "The method's code is not there, so what is in scope is not known.";
    private const string _nothing = "Nothing is in scope: the method is static and has no parameters or locals.";

    /// <summary>
    /// <c>this</c>, then the parameters, then the locals; a local the code shows under several names has a row for each.
    /// </summary>
    [ObservableProperty]
    public partial ImmutableArray<ScopeRow> Rows { get; private set; } = [];

    /// <summary>
    /// Why there are no rows; null when there are some.
    /// </summary>
    [ObservableProperty]
    public partial string? Message { get; private set; }

    /// <summary>
    /// Lists the symbols of a method as they stand at a position.
    /// </summary>
    /// <param name="symbols">What the method has, as <see cref="MethodListing.Symbols"/> lists it.</param>
    /// <param name="code">The method's decompiled code; null when there is none, and the locals then go by their numbers.</param>
    /// <param name="il">The method's original instructions; empty when they are not known.</param>
    /// <param name="index">The instruction the position is in front of; null when there is no position, and everything is then listed as available.</param>
    /// <param name="whyEmpty">Why <paramref name="symbols"/> and <paramref name="il"/> are empty, when the caller knows.</param>
    /// <param name="addedBy">The name of the hook that added a local, by the local's number; null for a local the method has by itself.</param>
    public void Update(
        ImmutableArray<ScopeSymbol> symbols,
        DecompiledMethod? code,
        ImmutableArray<ListedInstruction> il,
        int? index,
        string? whyEmpty = null,
        Func<int, string?>? addedBy = null)
    {
        var rows = ImmutableArray.CreateBuilder<ScopeRow>();
        var lines = code?.Text.Split('\n') ?? [];
        var position = index is { } at && code is not null ? LineOf(code, at) : null;
        var locals = 0;
        foreach (var symbol in symbols)
        {
            switch (symbol.Kind)
            {
                case ScopeKind.This:
                    rows.Add(new ScopeRow(symbol.Token, symbol.Type, "this instance", symbol.Token, true));
                    break;
                case ScopeKind.Parameter:
                    rows.Add(new ScopeRow(symbol.Name ?? symbol.Token, symbol.Type, "parameter " + symbol.Token, symbol.Token, true));
                    break;
                default:
                    var added = addedBy?.Invoke(locals) is { } hook ? $"local {symbol.Token}, added by {hook}" : null;
                    AddLocal(rows, symbol, locals++, code, lines, il, index, position, added);
                    break;
            }
        }

        var built = rows.ToImmutable();
        if (!Rows.SequenceEqual(built))
        {
            Rows = built;
        }

        Message = !symbols.IsEmpty ? null : il.IsEmpty ? whyEmpty ?? _noCode : _nothing;
    }

    private static void AddLocal(
        ImmutableArray<ScopeRow>.Builder rows,
        ScopeSymbol symbol,
        int number,
        DecompiledMethod? code,
        string[] lines,
        ImmutableArray<ListedInstruction> il,
        int? index,
        int? position,
        string? added)
    {
        var stores = il.Where(instruction => Sets(instruction, number)).Select(static instruction => instruction.Index).ToList();
        var shown = code?.Locals.Where(local => local.Index == number).ToList();
        if (code is null || shown is null or [])
        {
            // No name to go by: only whether anything has been stored can be told.
            var set = index is not { } at || stores.Count == 0 || stores[0] < at;
            var note = added is not null && set ? added
                : code is not null ? symbol.Token + ", not shown in the code"
                : set ? "local " + symbol.Token
                : symbol.Token + ", not set yet";

            rows.Add(new ScopeRow(symbol.Token, symbol.Type, note, symbol.Token, set));

            return;
        }

        // With several names in one slot, each store belongs to one of them (or to none that can be told).
        var owners = shown.Count > 1 ? stores.ToDictionary(static store => store, store => OwnerOf(store, shown, code, lines)) : null;
        var last = index is { } before ? stores.Where(store => store < before).Select(static store => (int?)store).LastOrDefault() : null;
        foreach (var local in shown)
        {
            int? first;
            int? setLine;
            if (owners is null)
            {
                first = FirstStore(local, stores, code, lines);
                setLine = first is { } store ? SetLine(code, store, local.Name, lines) : null;
            }
            else
            {
                first = stores.Where(store => owners[store]?.Local == local).Select(static store => (int?)store).FirstOrDefault();
                setLine = first is { } store ? owners[store]!.Line : null;
            }

            var note = added
                ?? (setLine is null
                    ? "local " + symbol.Token
                    : string.Create(CultureInfo.InvariantCulture, $"local {symbol.Token}, set at line {setLine}"));
            var available = true;
            if (position is { } line && !IsInScope(local, line))
            {
                note = string.Create(CultureInfo.InvariantCulture, $"{symbol.Token}, only in the {local.ScopeStatement} on line {local.ScopeStartLine}");
                available = false;
            }
            else if (index is { } at)
            {
                var notYet = owners is null ? first >= at : first is null || first >= at;
                if (notYet)
                {
                    note = setLine is null ? symbol.Token + ", not set yet" : string.Create(CultureInfo.InvariantCulture, $"{symbol.Token}, not set until line {setLine}");
                    available = false;
                }
                else if (owners is not null && (last is not { } stored || owners[stored]?.Local != local))
                {
                    // The slot holds what was stored last: under this name a hook would be passed that other value.
                    var other = last is { } value ? owners[value]?.Local.Name : null;
                    note = symbol.Token + (other is null ? ", may hold another value here" : ", holds " + other + " here");
                    available = false;
                }
            }

            rows.Add(new ScopeRow(local.Name, symbol.Type, note, symbol.Token, available));
        }
    }

    // The line of an "if" or a "while" runs in front of its block; what a loop header, a "using" or a "catch" declares is there on that line.
    private static bool IsInScope(DecompiledLocal local, int line) =>
        local.ScopeStatement is null
        || (line <= local.ScopeEndLine
            && (line > local.ScopeStartLine || (line == local.ScopeStartLine && local.ScopeStatement is "for" or "foreach" or "using" or "fixed" or "catch")));

    /// <summary>
    /// The first instruction that sets a local with one name: one on a line the name is in scope on, else the first there is.
    /// </summary>
    private static int? FirstStore(DecompiledLocal local, List<int> stores, DecompiledMethod code, string[] lines)
    {
        var inScope = stores.Where(store => SetLine(code, store, local.Name, lines) is { } line && IsOnScopeLines(local, line)).ToList();

        return inScope.Count > 0 ? inScope[0] : stores.Count > 0 ? stores[0] : null;
    }

    /// <summary>
    /// Which of the names of one slot a store sets: of the lines a store can stand for (see <see cref="SetLine"/>), the first that writes one of them, else the first
    /// that says one; the leftmost name of that line, which is the one a declaration or an assignment sets. Null when no line says a name.
    /// </summary>
    private static Owner? OwnerOf(int store, List<DecompiledLocal> names, DecompiledMethod code, string[] lines)
    {
        foreach (var writing in (ReadOnlySpan<bool>)[true, false])
        {
            foreach (var candidate in LinesOf(code, store))
            {
                if (candidate is not { } line || line > lines.Length)
                {
                    continue;
                }

                var found = names
                    .Where(local => IsOnScopeLines(local, line))
                    .Select(local => (Local: local, Match: Regex.Match(lines[line - 1], writing ? Writing(local.Name) : Saying(local.Name))))
                    .Where(static found => found.Match.Success)
                    .OrderBy(static found => found.Match.Index)
                    .FirstOrDefault();
                if (found.Local is not null)
                {
                    return new Owner(found.Local, line);
                }
            }
        }

        return null;
    }

    private static bool IsOnScopeLines(DecompiledLocal local, int line) =>
        local.ScopeStatement is null || (line >= local.ScopeStartLine && line <= local.ScopeEndLine);

    private static string Saying(string name) => @"\b" + Regex.Escape(name) + @"\b";

    // An assignment, a step, an "out" or "ref" argument, or the declaration of a loop, "catch" or pattern variable.
    private static string Writing(string name)
    {
        var word = Regex.Escape(name) + @"\b";

        return $@"(?<![\w.]){word}\s*(?:(?:[-+*/%&|^]|<<|>>|\?\?)?=(?![=>])|\+\+|--)|(?:\+\+|--){word}|\b(?:out|ref)\s+(?:[\w.<>\[\]?]+\s+)?{word}|\bforeach\s*\([^)]*?\s{word}\s+in\b|\bcatch\s*\([^)]*\s{word}|\bis\s+[\w.<>\[\]?]+\s+{word}";
    }

    private static bool Says(string[] lines, int line, string name) => line <= lines.Length && Regex.IsMatch(lines[line - 1], Saying(name));

    // The statement a store is in, the one in front and the one behind.
    private static int?[] LinesOf(DecompiledMethod code, int store)
    {
        var anchor = code.MapInstruction(store);

        return [anchor.Statement?.StartLine, anchor.Previous?.StartLine, anchor.Next?.StartLine];
    }

    /// <summary>
    /// The line that sets a local. The decompiler's ranges are not exact about a store: it can fall between two statements (the variable of a <c>catch</c>) or into the one
    /// behind the one that says it (after a short-circuit). So it is the store's statement, the one in front or the one behind, whichever says the name first; else the
    /// store's own, or the one in front.
    /// </summary>
    private static int? SetLine(DecompiledMethod code, int store, string name, string[] lines)
    {
        var candidates = LinesOf(code, store);

        return candidates.FirstOrDefault(candidate => candidate is { } line && Says(lines, line, name)) ?? candidates.FirstOrDefault(candidate => candidate is not null);
    }

    /// <summary>
    /// The line an instruction runs on: its statement's, or for one no statement covers the next statement's, else the one in front.
    /// </summary>
    private static int? LineOf(DecompiledMethod code, int instruction)
    {
        var anchor = code.MapInstruction(instruction);

        return (anchor.Statement ?? anchor.Next ?? anchor.Previous)?.StartLine;
    }

    /// <summary>
    /// Whether an instruction reads, writes or takes the address of a local.
    /// </summary>
    internal static bool Uses(ListedInstruction instruction, int local) => Sets(instruction, local) || instruction.OpCode switch
    {
        "ldloc.0" => local == 0,
        "ldloc.1" => local == 1,
        "ldloc.2" => local == 2,
        "ldloc.3" => local == 3,
        "ldloc.s" or "ldloc" => int.TryParse(instruction.Operand, NumberStyles.None, CultureInfo.InvariantCulture, out var operand) && operand == local,
        _ => false
    };

    // A store, or taking the address, which is how an "out" argument sets a local.
    private static bool Sets(ListedInstruction instruction, int local) => instruction.OpCode switch
    {
        "stloc.0" => local == 0,
        "stloc.1" => local == 1,
        "stloc.2" => local == 2,
        "stloc.3" => local == 3,
        "stloc.s" or "stloc" or "ldloca.s" or "ldloca" => int.TryParse(instruction.Operand, NumberStyles.None, CultureInfo.InvariantCulture, out var operand) && operand == local,
        _ => false
    };

    private sealed record Owner(DecompiledLocal Local, int Line);
}
