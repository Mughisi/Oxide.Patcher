using System.Collections.Concurrent;
using System.Collections.Immutable;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// Where the code view draws a hook, and which instruction "Hook here" on a line picks, over compiled corpus methods.
/// </summary>
public class HookCodeMapperTests
{
    private const string _modifiedReason = "The index counts instructions that earlier hooks added, so it has no place in the original code.";
    private const string _beyondReason = "The injection index is beyond the end of the method.";

    private const string _source = """
        using System;
        using System.Collections.Generic;

        public class Sample
        {
            private int _v;

            public static void Use(int x) { Console.WriteLine(x); }

            public void Straight(int a) { _v = a; _v += 2; Use(_v); }

            public void Guard(int a) { if (a > 3) { return; } Use(11); if (a < 0) { throw new Exception(); } Use(12); }

            public void For(int n) { for (int i = 0; i < n; i++) { Use(i); if (i == 7) { break; } } Use(9); }

            public int TryFinally(int n) { try { Use(n); if (n > 2) { return n; } Use(11); } finally { Use(55); } return 0; }

            public void Array(int a) { Use(10); foreach (var x in new int[a]) { if (x == 1) { continue; } if (x == 2) { continue; } Use(11); } Use(12); }

            public void Switch(int a) { switch (a) { case 0: Use(20); break; case 1: Use(21); break; case 2: Use(22); break; case 3: Use(23); break; } Use(12); }

            public void Lambda(List<int> l) { Use(11); int k = _v; l.ForEach(x => { Use(x + k); Use(21); }); Use(12); }

            public IEnumerable<int> Iterator(int n) { Use(n); yield return 1; Use(12); }
        }
        """;

    private static readonly string[] _mapped = ["Straight", "Guard", "For", "TryFinally", "Array", "Switch", "Lambda"];
    private static readonly ConcurrentDictionary<bool, byte[]> _images = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string, bool> Methods()
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in _mapped)
        {
            data.Add(name, false);
            data.Add(name, true);
        }

        return data;
    }

    private static async Task<Sample> LoadAsync(string method, bool optimized = true)
    {
        var image = _images.GetOrAdd(optimized, static o => o ? TestGame.CompileOptimized(_source, "Game") : TestGame.Compile(_source, "Game"));
        using var session = new DecompilerSession(TestGame.Folder(("Game.dll", image), ("System.Collections.dll", TestGame.Reference("System.Collections.dll"))));
        var result = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "Sample", method), Token);
        Assert.True(result.Outcome == DecompileOutcome.Ok, result.Message);
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image));
        var il = MethodListing.Read(assembly.MainModule.GetType("Sample").Methods.First(m => m.Name == method));

        return new Sample(result.Method!, il);
    }

    [Fact]
    public async Task An_Original_index_at_a_statement_start_is_Placed_on_that_line_with_Boundary()
    {
        var sample = await LoadAsync("Straight");
        var line = sample.LineOf("_v += 2;");
        var entry = sample.Code.StatementAtLine(line)!.EntryInstruction!.Value;

        var placement = HookCodeMapper.Place(Hooks.Simple(entry), sample.Code, sample.Il, []);

        Assert.Equal(new HookPlacement(PlacementState.Placed, entry, sample.Il[entry].Offset, line, AnchorKind.Boundary, null), placement);
    }

    [Fact]
    public async Task Every_kind_of_hook_with_an_index_is_placed()
    {
        var sample = await LoadAsync("Straight");
        var line = sample.LineOf("Use(_v);");
        var entry = sample.Code.StatementAtLine(line)!.EntryInstruction!.Value;

        foreach (var hook in (HookDefinition[])[Hooks.Simple(entry), Hooks.Modify(entry), Hooks.InitOxide(entry)])
        {
            var placement = HookCodeMapper.Place(hook, sample.Code, sample.Il, []);

            Assert.Equal((PlacementState.Placed, line, AnchorKind.Boundary), (placement.State, placement.Line, placement.Anchor));
        }
    }

    [Fact]
    public async Task An_Original_index_inside_a_statement_is_Placed_with_InsideStatement_and_a_reason()
    {
        var sample = await LoadAsync("Straight");
        var line = sample.LineOf("_v += 2;");
        var index = sample.Code.StatementAtLine(line)!.EntryInstruction!.Value + 1;

        var placement = HookCodeMapper.Place(Hooks.Simple(index), sample.Code, sample.Il, []);

        Assert.Equal(PlacementState.Placed, placement.State);
        Assert.Equal(line, placement.Line);
        Assert.Equal(index, placement.InstructionIndex);
        Assert.Equal(sample.Il[index].Offset, placement.IlOffset);
        Assert.Equal(AnchorKind.InsideStatement, placement.Anchor);
        Assert.Equal("The hook runs in the middle of this statement.", placement.Reason);
    }

    // A range can begin with the jump of the statement before: a byte-wise "Boundary" that is not the statement's entry.
    [Theory]
    [MemberData(nameof(Methods))]
    public async Task A_position_in_front_of_a_statements_own_code_is_not_a_Boundary_and_says_so(string method, bool optimized)
    {
        var sample = await LoadAsync(method, optimized);

        Assert.All(sample.Code.Statements.Where(s => s.EntryInstruction > s.InstructionStart), statement =>
        {
            var placement = HookCodeMapper.Place(Hooks.Simple(statement.InstructionStart), sample.Code, sample.Il, []);

            Assert.Equal((PlacementState.Placed, statement.StartLine, AnchorKind.InsideStatement), (placement.State, placement.Line, placement.Anchor));
            Assert.Equal("The hook is in front of instructions of the code before this statement, so it may not run exactly when the statement starts.", placement.Reason);
        });
    }

    [Fact]
    public async Task Some_corpus_statement_begins_in_front_of_its_entry()
    {
        var found = 0;
        foreach (var method in _mapped)
        {
            foreach (var optimized in (bool[])[false, true])
            {
                found += (await LoadAsync(method, optimized)).Code.Statements.Count(s => s.EntryInstruction > s.InstructionStart);
            }
        }

        Assert.True(found > 0, "the test above would check nothing");
    }

    [Theory]
    [InlineData("Array", "foreach")]
    [InlineData("Switch", "Use(20);")]
    public async Task A_position_in_a_statement_without_a_safe_entry_is_Placed_with_the_reason_it_has_none(string method, string line)
    {
        var sample = await LoadAsync(method);
        var statement = sample.Code.StatementAtLine(sample.LineOf(line))!;
        Assert.Null(statement.EntryInstruction);

        var placement = HookCodeMapper.Place(Hooks.Simple(statement.InstructionStart), sample.Code, sample.Il, []);

        Assert.Equal((PlacementState.Placed, statement.StartLine, AnchorKind.InsideStatement), (placement.State, placement.Line, placement.Anchor));
        Assert.Equal(statement.NoEntryReason, placement.Reason);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(10_000)]
    [InlineData(-1)]
    public async Task A_Modified_index_behind_a_hook_that_changed_the_body_is_NotMappable_with_the_exact_reason(int index)
    {
        var sample = await LoadAsync("Straight");
        var hook = Hooks.Simple(index, IndexBase.Modified);

        var placement = HookCodeMapper.Place(hook, sample.Code, sample.Il, [Hooks.Simple(0, name: "Earlier"), hook]);

        Assert.Equal(new HookPlacement(PlacementState.NotMappable, null, null, null, null, _modifiedReason), placement);
    }

    [Fact]
    public async Task A_Modified_hook_that_is_applied_first_is_placed_like_an_Original_one()
    {
        var sample = await LoadAsync("Straight");
        var line = sample.LineOf("_v += 2;");
        var entry = sample.Code.StatementAtLine(line)!.EntryInstruction!.Value;
        var expected = new HookPlacement(PlacementState.Placed, entry, sample.Il[entry].Offset, line, AnchorKind.Boundary, null);

        foreach (var hook in (HookDefinition[])[Hooks.Simple(entry, IndexBase.Modified), Hooks.Modify(entry, IndexBase.Modified), Hooks.InitOxide(entry, IndexBase.Modified)])
        {
            Assert.Equal(expected, HookCodeMapper.Place(hook, sample.Code, sample.Il, [hook, Hooks.Simple(0, name: "Later")]));
        }
    }

    // The engine does not weave these, or weaving them changes no instruction.
    [Fact]
    public async Task Hooks_applied_before_that_change_nothing_leave_a_Modified_index_placeable()
    {
        var sample = await LoadAsync("Straight");
        var entry = sample.Code.StatementAtLine(sample.LineOf("Use(_v);"))!.EntryInstruction!.Value;
        var hook = Hooks.Simple(entry, IndexBase.Modified);
        var flagged = Hooks.Simple(0, name: "Flagged") with { Flagged = true };
        HookDefinition[] before =
        [
            flagged,
            Hooks.Simple(0, name: "Clone") with { BaseHookName = "Flagged" },
            Hooks.Simple(0, name: "CloneOfClone") with { BaseHookName = "Clone" },
            Hooks.InitOxide(0, name: "Disabled") with { Disabled = true },
            Hooks.Modify(1, IndexBase.Modified, name: "Empty"),
        ];

        var placement = HookCodeMapper.Place(hook, sample.Code, sample.Il, [.. before, hook]);

        Assert.Equal((PlacementState.Placed, entry, AnchorKind.Boundary), (placement.State, placement.InstructionIndex, placement.Anchor));
    }

    public static TheoryData<string> BodyChanging() => new("Simple", "Original", "Init", "Insert", "Remove", "Unknown", "Clone", "CloneOfDisabled", "Cycle");

    [Theory]
    [MemberData(nameof(BodyChanging))]
    public async Task A_hook_applied_before_that_changes_the_body_leaves_a_Modified_index_without_a_place(string kind)
    {
        var sample = await LoadAsync("Straight");
        var hook = Hooks.Simple(1, IndexBase.Modified);
        HookDefinition[] before = kind switch
        {
            "Simple" => [Hooks.Simple(0, IndexBase.Modified, name: "Earlier")],
            "Original" => [Hooks.Simple(0, name: "Earlier")],
            "Init" => [Hooks.InitOxide(0, name: "Earlier")],
            "Insert" => [Hooks.Modify(0, name: "Earlier") with { Instructions = [new InstructionData("nop", OpType.None, null, false)] }],
            "Remove" => [Hooks.Modify(0, name: "Earlier") with { RemoveCount = 1 }],
            "Unknown" => [Hooks.WithoutIndex()],
            "Clone" => [Hooks.Simple(0, name: "Earlier") with { BaseHookName = "NotFlagged" }],

            // A disabled base is not in the merged project, so the engine applies its clone on its own.
            "CloneOfDisabled" => [Hooks.Simple(0, name: "Off") with { Disabled = true, Flagged = true }, Hooks.Simple(0, name: "Earlier") with { BaseHookName = "Off" }],
            // The engine applies neither of the two, but the mapper does not work that out: it stays on the safe side.
            _ => [Hooks.Simple(0, name: "A") with { BaseHookName = "B" }, Hooks.Simple(0, name: "B") with { BaseHookName = "A" }],
        };

        var placement = HookCodeMapper.Place(hook, sample.Code, sample.Il, [.. before, hook]);

        Assert.Equal(new HookPlacement(PlacementState.NotMappable, null, null, null, null, _modifiedReason), placement);
    }

    [Fact]
    public async Task A_Modified_hook_that_is_not_among_the_hooks_has_no_place()
    {
        var sample = await LoadAsync("Straight");
        var hook = Hooks.Simple(1, IndexBase.Modified);

        foreach (var others in (HookDefinition[][])[[], [Hooks.Simple(0, name: "Other")]])
        {
            var placement = HookCodeMapper.Place(hook, sample.Code, sample.Il, others);

            Assert.Equal(
                new HookPlacement(PlacementState.NotMappable, null, null, null, null, "The order the hooks of this method are applied in is not known, so this index cannot be placed."),
                placement);
        }
    }

    [Fact]
    public void WhyIndexHasNoPlace_says_the_rule_of_Place_without_the_decompiled_code()
    {
        var earlier = Hooks.Simple(0, name: "Earlier");
        var modified = Hooks.Simple(1, IndexBase.Modified);
        var original = Hooks.Simple(1, name: "Original");

        Assert.Equal(_modifiedReason, HookCodeMapper.WhyIndexHasNoPlace(modified, [earlier, modified]));
        Assert.Null(HookCodeMapper.WhyIndexHasNoPlace(modified, [modified, earlier]));
        Assert.Null(HookCodeMapper.WhyIndexHasNoPlace(original, [earlier, original]));
        Assert.Null(HookCodeMapper.WhyIndexHasNoPlace(Hooks.WithoutIndex(), [earlier]));
        Assert.NotNull(HookCodeMapper.WhyIndexHasNoPlace(modified, []));
        Assert.Throws<ArgumentNullException>(() => HookCodeMapper.WhyIndexHasNoPlace(null!, []));
        Assert.Throws<ArgumentNullException>(() => HookCodeMapper.WhyIndexHasNoPlace(modified, null!));
    }

    [Fact]
    public async Task A_Modified_index_beyond_an_unchanged_body_is_OutOfRange()
    {
        var sample = await LoadAsync("Straight");
        var hook = Hooks.Simple(sample.Il.Length, IndexBase.Modified);

        var placement = HookCodeMapper.Place(hook, sample.Code, sample.Il, [hook]);

        Assert.Equal(new HookPlacement(PlacementState.OutOfRange, null, null, null, null, _beyondReason), placement);
    }

    // The hooks are given as the engine applies them, which is not always by Order: a custom layer comes after the base layer.
    [Fact]
    public async Task MarkersFor_takes_the_apply_order_from_the_given_sequence_not_from_Order()
    {
        var sample = await LoadAsync("Straight");
        var first = sample.Code.StatementAtLine(sample.LineOf("_v = a;"))!.EntryInstruction!.Value;
        var second = sample.Code.StatementAtLine(sample.LineOf("_v += 2;"))!.EntryInstruction!.Value;
        var baseLayer = Hooks.Simple(second, IndexBase.Modified, "Base", order: 9);
        var customLayer = Hooks.Simple(first, IndexBase.Modified, "Custom", order: 0);

        var markers = HookCodeMapper.MarkersFor([baseLayer, customLayer], sample.Code, sample.Il);

        Assert.Equal("OnBase", Assert.Single(markers).HookName);
    }

    [Fact]
    public async Task An_index_beyond_the_body_is_OutOfRange()
    {
        var sample = await LoadAsync("Straight");

        foreach (var index in (int[])[sample.Il.Length, sample.Il.Length + 100])
        {
            var placement = HookCodeMapper.Place(Hooks.Simple(index), sample.Code, sample.Il, []);

            Assert.Equal(new HookPlacement(PlacementState.OutOfRange, null, null, null, null, _beyondReason), placement);
        }

        var negative = HookCodeMapper.Place(Hooks.Simple(-1), sample.Code, sample.Il, []);
        Assert.Equal(new HookPlacement(PlacementState.OutOfRange, null, null, null, null, "The injection index is negative."), negative);
    }

    [Fact]
    public async Task A_hook_without_an_injection_index_is_NoIndex()
    {
        var sample = await LoadAsync("Straight");

        var placement = HookCodeMapper.Place(Hooks.WithoutIndex(), sample.Code, sample.Il, []);

        Assert.Equal((PlacementState.NoIndex, null, null), (placement.State, placement.Line, placement.InstructionIndex));
        Assert.NotEmpty(placement.Reason!);
    }

    [Fact]
    public async Task An_index_no_statement_covers_is_NotMappable_with_the_maps_reason()
    {
        var sample = await LoadAsync("Iterator");

        var placement = HookCodeMapper.Place(Hooks.Simple(0), sample.Code, sample.Il, []);

        Assert.Equal(new HookPlacement(PlacementState.NotMappable, 0, 0, null, AnchorKind.Unmapped, sample.Code.NoMapReason), placement);
    }

    [Fact]
    public async Task Two_hooks_on_one_line_give_two_markers_in_Order_order()
    {
        var sample = await LoadAsync("Straight");
        var line = sample.LineOf("_v += 2;");
        var entry = sample.Code.StatementAtLine(line)!.EntryInstruction!.Value;
        var first = sample.Code.StatementAtLine(sample.LineOf("_v = a;"))!.EntryInstruction!.Value;

        var markers = HookCodeMapper.MarkersFor(
            [Hooks.Simple(entry, name: "Later", order: 7), Hooks.Modify(entry + 1, name: "Sooner", order: 3), Hooks.InitOxide(first, name: "Top", order: 9)],
            sample.Code,
            sample.Il);

        Assert.Equal(["OnTop", "OnSooner", "OnLater"], markers.Select(m => m.HookName));
        Assert.Equal([sample.LineOf("_v = a;"), line, line], markers.Select(m => m.Line));
        Assert.Equal(Hooks.Modify(0, name: "Sooner").Id, markers[1].HookId);
        Assert.Equal(AnchorKind.InsideStatement, markers[1].Placement.Anchor);
        Assert.Equal(HookCodeMapper.Place(Hooks.Simple(entry), sample.Code, sample.Il, []), markers[2].Placement);
    }

    [Fact]
    public async Task A_marker_says_that_its_hook_is_flagged_or_switched_off()
    {
        var sample = await LoadAsync("Straight");
        var entry = sample.Code.StatementAtLine(sample.LineOf("_v += 2;"))!.EntryInstruction!.Value;

        var markers = HookCodeMapper.MarkersFor(
            [
                Hooks.Simple(entry, name: "Fine", order: 0),
                Hooks.Simple(entry, name: "Flagged", order: 1) with { Flagged = true },
                Hooks.Simple(entry, name: "Off", order: 2) with { Disabled = true },
            ],
            sample.Code,
            sample.Il);

        Assert.Equal([(false, false), (true, false), (false, true)], markers.Select(m => (m.IsFlagged, m.IsDisabled)));
    }

    [Fact]
    public async Task Markers_are_only_given_to_hooks_that_have_a_line()
    {
        var sample = await LoadAsync("Straight");

        var markers = HookCodeMapper.MarkersFor(
            [Hooks.Simple(500, name: "Beyond"), Hooks.Simple(0, IndexBase.Modified, "Legacy"), Hooks.WithoutIndex(), Hooks.Simple(0, name: "Placed", hookName: "OnCall")],
            sample.Code,
            sample.Il);

        var marker = Assert.Single(markers);
        Assert.Equal("OnCall", marker.HookName);
        Assert.Empty(HookCodeMapper.MarkersFor([], sample.Code, sample.Il));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InstructionIndexForLine_returns_the_entry_of_the_statement_and_null_for_a_brace_line(bool optimized)
    {
        var sample = await LoadAsync("Straight", optimized);

        var index = HookCodeMapper.InstructionIndexForLine(sample.Code, sample.Il, sample.LineOf("_v += 2;"), out var reason);

        Assert.Equal(sample.Code.StatementAtLine(sample.LineOf("_v += 2;"))!.EntryInstruction, index);
        Assert.NotNull(index);
        Assert.Null(reason);
        Assert.Equal(index, HookCodeMapper.InstructionIndexForLine(sample.Code, sample.Il, sample.LineOf("_v += 2;")));
        for (var line = -1; line <= sample.Lines.Length + 2; line++)
        {
            if (line < 1 || line > sample.Lines.Length || sample.Lines[line - 1].Trim() is "" or "{" or "}")
            {
                Assert.Null(HookCodeMapper.InstructionIndexForLine(sample.Code, sample.Il, line, out var why));
                Assert.Equal("There is no statement on this line.", why);
            }
        }
    }

    [Fact]
    public async Task InstructionIndexForLine_never_picks_the_first_instruction_of_a_range_that_is_not_the_entry()
    {
        foreach (var method in _mapped)
        {
            var sample = await LoadAsync(method);
            for (var line = 1; line <= sample.Lines.Length; line++)
            {
                Assert.Equal(sample.Code.StatementAtLine(line)?.EntryInstruction, HookCodeMapper.InstructionIndexForLine(sample.Code, sample.Il, line));
            }
        }
    }

    [Theory]
    [InlineData("Array", "foreach")]
    [InlineData("Switch", "Use(20);")]
    public async Task A_line_without_a_safe_entry_gives_no_index_and_the_statements_reason(string method, string line)
    {
        var sample = await LoadAsync(method);
        var number = sample.LineOf(line);

        Assert.Null(HookCodeMapper.InstructionIndexForLine(sample.Code, sample.Il, number, out var reason));

        Assert.Equal(sample.Code.StatementAtLine(number)!.NoEntryReason, reason);
        Assert.NotNull(reason);
    }

    [Fact]
    public async Task An_unmapped_line_gives_no_index_and_says_why()
    {
        var lambda = await LoadAsync("Lambda");
        var inside = lambda.LineOf("Use(21);");
        var iterator = await LoadAsync("Iterator");

        Assert.Null(HookCodeMapper.InstructionIndexForLine(lambda.Code, lambda.Il, inside, out var lambdaReason));
        Assert.Equal(lambda.Code.UnmappedAtLine(inside)!.Reason, lambdaReason);
        Assert.Null(HookCodeMapper.InstructionIndexForLine(iterator.Code, iterator.Il, iterator.LineOf("Use(n);"), out var iteratorReason));
        Assert.Equal(iterator.Code.NoMapReason, iteratorReason);
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task Place_then_InstructionIndexForLine_round_trips_for_every_boundary_statement(string method, bool optimized)
    {
        var sample = await LoadAsync(method, optimized);
        var tripped = 0;

        foreach (var statement in sample.Code.Statements)
        {
            if (statement.EntryInstruction is not { } entry)
            {
                continue;
            }

            var placement = HookCodeMapper.Place(Hooks.Simple(entry), sample.Code, sample.Il, []);
            Assert.Equal((PlacementState.Placed, statement.StartLine, AnchorKind.Boundary), (placement.State, placement.Line, placement.Anchor));
            Assert.Null(placement.Reason);

            // A line stands for one statement: the parts of a loop header share it, and a closing brace has none to offer.
            if (HookCodeMapper.InstructionIndexForLine(sample.Code, sample.Il, statement.StartLine) is { } picked
                && sample.Code.StatementAtLine(statement.StartLine) == statement)
            {
                tripped++;
                Assert.Equal(entry, picked);
            }
        }

        for (var line = 1; line <= sample.Lines.Length; line++)
        {
            if (HookCodeMapper.InstructionIndexForLine(sample.Code, sample.Il, line) is { } picked)
            {
                var placement = HookCodeMapper.Place(Hooks.Simple(picked), sample.Code, sample.Il, []);
                Assert.Equal(AnchorKind.Boundary, placement.Anchor);
                Assert.Equal(picked, HookCodeMapper.InstructionIndexForLine(sample.Code, sample.Il, placement.Line!.Value));
            }
        }

        Assert.True(tripped > 0);
    }

    [Fact]
    public async Task A_listing_that_does_not_match_the_code_gives_no_index()
    {
        var sample = await LoadAsync("Straight");
        var line = sample.LineOf("Use(_v);");

        Assert.Null(HookCodeMapper.InstructionIndexForLine(sample.Code, [], line, out var reason));
        Assert.Equal("The listed instructions do not match the decompiled code.", reason);
    }

    [Fact]
    public async Task Null_arguments_and_a_default_listing_are_programming_errors()
    {
        var sample = await LoadAsync("Straight");
        var hook = Hooks.Simple(0);

        Assert.Throws<ArgumentNullException>(() => HookCodeMapper.Place(null!, sample.Code, sample.Il, []));
        Assert.Throws<ArgumentNullException>(() => HookCodeMapper.Place(hook, null!, sample.Il, []));
        Assert.Throws<ArgumentException>(() => HookCodeMapper.Place(hook, sample.Code, default, []));
        Assert.Throws<ArgumentNullException>(() => HookCodeMapper.MarkersFor(null!, sample.Code, sample.Il));
        Assert.Throws<ArgumentNullException>(() => HookCodeMapper.MarkersFor([], null!, sample.Il));
        Assert.Throws<ArgumentException>(() => HookCodeMapper.MarkersFor([], sample.Code, default));
        Assert.Throws<ArgumentNullException>(() => HookCodeMapper.InstructionIndexForLine(null!, sample.Il, 1));
        Assert.Throws<ArgumentException>(() => HookCodeMapper.InstructionIndexForLine(sample.Code, default, 1));
    }

    [Fact]
    public async Task PlaceAt_places_an_index_of_the_body_the_code_shows()
    {
        var sample = await LoadAsync("Straight");
        var line = sample.LineOf("_v += 2;");
        var entry = sample.Code.StatementAtLine(line)!.EntryInstruction!.Value;

        Assert.Equal(new HookPlacement(PlacementState.Placed, entry, sample.Il[entry].Offset, line, AnchorKind.Boundary, null), HookCodeMapper.PlaceAt(entry, sample.Code, sample.Il));

        var inside = HookCodeMapper.PlaceAt(entry + 1, sample.Code, sample.Il);
        Assert.Equal((PlacementState.Placed, (int?)line, AnchorKind.InsideStatement), (inside.State, inside.Line, inside.Anchor));
        Assert.Equal("The hook runs in the middle of this statement.", inside.Reason);
    }

    [Fact]
    public async Task PlaceAt_says_why_an_index_has_no_place()
    {
        var sample = await LoadAsync("Straight");

        var negative = HookCodeMapper.PlaceAt(-1, sample.Code, sample.Il);
        var beyond = HookCodeMapper.PlaceAt(sample.Il.Length, sample.Code, sample.Il);

        Assert.Equal((PlacementState.OutOfRange, "The injection index is negative."), (negative.State, negative.Reason));
        Assert.Equal((PlacementState.OutOfRange, _beyondReason), (beyond.State, beyond.Reason));
        Assert.Throws<ArgumentNullException>(() => HookCodeMapper.PlaceAt(0, null!, sample.Il));
        Assert.Throws<ArgumentException>(() => HookCodeMapper.PlaceAt(0, sample.Code, default));
    }

    private sealed record Sample(DecompiledMethod Code, ImmutableArray<ListedInstruction> Il)
    {
        public string[] Lines => Code.Text.Split('\n');

        public int LineOf(string start) =>
            Array.FindIndex(Lines, l => l.TrimStart().StartsWith(start, StringComparison.Ordinal)) is var i and >= 0
                ? i + 1
                : throw new InvalidOperationException($"'{start}' starts no line of:\n{Code.Text}");
    }
}
