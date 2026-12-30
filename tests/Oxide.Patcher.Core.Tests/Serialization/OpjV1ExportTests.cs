using System.Globalization;
using System.Text;
using Mono.Cecil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Golden;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;
using static Oxide.Patcher.Serialization.OpjV1ExportShapes;

namespace Oxide.Patcher.Serialization;

/// <summary>
/// The exported legacy file against the project: whatever is in the file is applied where the project applies it, by the old patcher and by this one,
/// and whatever is not in the file is reported.
/// </summary>
[Collection(GoldenSerial.Name)]
public sealed class OpjV1ExportTests
{
    private static ResolvedProject Merge(Project project) => new LayerMerger().Merge(project);

    private static Exported Export(params HookDefinition[][] layers) => Export(ProjectOf([.. layers.Select(static l => l.ToList())]));

    private static Exported Export(Project project)
    {
        var resolved = Merge(project);
        var result = OpjV1Writer.WriteWithDiagnostics(resolved);
        var (file, _) = LegacyOpjReader.Read(result.Content);
        Assert.NotNull(file);

        return new Exported(resolved, file, [.. file.Layers.Single().Manifests.Single().Hooks], [.. result.Diagnostics.Where(static d => d.Code == DiagnosticCodes.LegacyExportHookSkipped)], [.. result.Diagnostics]);
    }

    private sealed record Exported(ResolvedProject Project, Project File, HookDefinition[] Hooks, Diagnostic[] Skipped, Diagnostic[] Diagnostics)
    {
        public string[] Names => [.. Hooks.Select(static h => h.Name)];

        public string ReasonOf(string hook) => Assert.Single(Skipped, d => d.Message.StartsWith($"Hook '{hook}'", StringComparison.Ordinal)).Message;

        public string? BaseOf(string hook) => Hooks.Single(h => h.Name == hook).BaseHookName;
    }

    /// <summary>
    /// Null when the file does in both patchers what the project does without the reported hooks; else what is wrong.
    /// </summary>
    private static string? Difference(Exported export)
    {
        var all = export.Project.Manifests.Single().Hooks.Select(static h => h.Hook.Name).ToHashSet(StringComparer.Ordinal);
        var missing = all.Except(export.Names, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        if (missing.Count != export.Skipped.Length || missing.Any(m => !export.Skipped.Any(d => d.Message.StartsWith($"Hook '{m}'", StringComparison.Ordinal))))
        {
            return "a hook is missing without a report";
        }

        var expected = ThisPatcher(export.Project);
        Dictionary<string, Body> old;
        try
        {
            old = OldPatcher(export.Hooks);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return "the old patcher cannot take the file: " + ex.Message;
        }

        foreach (var (who, actual) in new[] { ("the old patcher", old), ("this patcher", ThisPatcher(Merge(export.File))) })
        {
            foreach (var method in expected.Keys.Union(actual.Keys, StringComparer.Ordinal))
            {
                var project = expected.GetValueOrDefault(method) ?? new Body();
                var file = actual.GetValueOrDefault(method) ?? new Body();

                // What a left out hook removed is still there in the file.
                var kept = missing.SelectMany(m => project.Removed.GetValueOrDefault(m) ?? []).ToHashSet(StringComparer.Ordinal);
                var wanted = string.Join(' ', project.Instructions.Where(i => !missing.Contains(i.Split(':')[0])));
                var got = string.Join(' ', file.Instructions.Where(i => !kept.Contains(i)));
                if (wanted != got)
                {
                    return $"{who} makes of {method}\n  {got}\nthe project makes\n  {wanted}";
                }
            }
        }

        return null;
    }

    private static void SamePatch(Exported export) => Assert.Null(Difference(export));

    // ---------------------------------------------------------------- layers

    private static Layer LayerOf(string name, LayerRole role, params HookDefinition[] hooks) =>
        new(name, role, false, null, [new Manifest(Assembly, [.. hooks], [], [])]);

    private static Project Stack(params Layer[] layers) => new("Stack", "unused", null, [.. layers]);

    [Fact]
    public async Task A_project_whose_layers_have_no_base_role_merges_patches_and_exports()
    {
        const string game = "public class Holder { public int Counter; public void M(int a) { Counter += a; } public void N(int a) { Counter += a; } }";
        var export = Export(Stack(
            LayerOf("first", LayerRole.Custom, Simple("M", "A", 0)),
            LayerOf("second", LayerRole.Custom, Simple("N", "B", 0))));
        var store = PatchEngineFixture.Store((Assembly, game));

        var report = await PatchEngineFixture.Run(PatchEngineFixture.Engine(), export.Project, store);

        Assert.Empty(export.Project.Diagnostics);
        Assert.Equal([HookOutcome.Applied, HookOutcome.Applied], PatchEngineFixture.Outcomes(report));
        Assert.Equal(["A", "B"], export.Names);
        Assert.Empty(export.Diagnostics);
        SamePatch(export);
    }

    [Fact]
    public void The_export_lists_hooks_in_layer_order()
    {
        var export = Export(Stack(
            LayerOf("first", LayerRole.Custom, Simple("M", "A", 0, 5)),
            LayerOf("second", LayerRole.Base, Simple("N", "B", 0))));

        Assert.Equal(["A", "B"], export.Names);
        SamePatch(export);
    }

    [Fact]
    public void Two_layers_with_one_name_export_in_list_order()
    {
        // Neither the name nor the role says where a layer stands, and the hooks' own orders point the other way.
        var export = Export(Stack(
            LayerOf("same", LayerRole.Base, Simple("M", "A", 0, 5)),
            LayerOf("other", LayerRole.Custom, Simple("N", "B", 0, 3)),
            LayerOf("same", LayerRole.Custom, Simple("O", "C", 0))));

        Assert.Equal(["A", "B", "C"], export.Names);
        SamePatch(export);
    }

    // ---------------------------------------------------------------- shapes

    [Fact]
    public void An_override_in_a_custom_layer_keeps_the_place_of_the_hook_it_replaces()
    {
        var a = Simple("M", "A", 0);

        var export = Export([a, Simple("M", "B", 5, 1)], [a with { ArgumentString = "this" }]);

        Assert.Empty(export.Diagnostics);
        Assert.Equal(["A", "B"], export.Names);
        SamePatch(export);
    }

    [Fact]
    public void Only_the_hooks_of_the_method_that_needs_it_are_reordered()
    {
        var a = Simple("M", "A", 0, 1);

        var export = Export([Simple("N", "First", 0), a, Simple("N", "Base", 2, 2), Simple("M", "B", 5, 3), Simple("N", "Mid", 1, 4), Simple("N", "Clone", 4, 5, "Base")], [a with { InjectionIndex = 1 }]);

        Assert.Empty(export.Diagnostics);
        Assert.Equal(["First", "Base", "A", "Mid", "Clone", "B"], export.Names);
        Assert.Equal("Base", export.BaseOf("Clone"));
        SamePatch(export);
    }

    [Fact]
    public void A_clone_in_another_layer_than_its_base_is_written_without_the_link_that_would_move_the_base()
    {
        var export = Export([Simple("M", "A", 0), Simple("M", "B", 5, 1)], [Simple("M", "C", 9, 0, "A")]);

        Assert.Equal(["A", "B", "C"], export.Names);
        Assert.Null(export.BaseOf("C"));
        Assert.Empty(export.Skipped);
        var note = Assert.Single(export.Diagnostics);
        Assert.Equal((DiagnosticCodes.LegacyExportCloneUnlinked, Severity.Info), (note.Code, note.Severity));
        Assert.Contains("'C'", note.Message, StringComparison.Ordinal);
        Assert.Contains("'A'", note.Message, StringComparison.Ordinal);
        SamePatch(export);
    }

    [Fact]
    public void Of_two_clones_of_one_base_one_keeps_the_link()
    {
        var export = Export([Simple("M", "A", 0)], [Simple("M", "C1", 3, 0, "A"), Simple("M", "C2", 6, 1, "A")]);

        Assert.Equal(["A", "C1", "C2"], export.Names);
        Assert.Equal(("A", null), (export.BaseOf("C1"), export.BaseOf("C2")));
        Assert.Empty(export.Skipped);
        SamePatch(export);
    }

    [Fact]
    public void A_base_on_another_method_than_its_clone_is_patched_where_the_project_patches_it()
    {
        var a = Simple("M", "A", 0);

        var export = Export([a, Simple("M", "B", 5, 1, "A")], [a with { Signature = SignatureOf("N") }]);

        Assert.Equal(2, export.Hooks.Length);
        Assert.Null(export.BaseOf("B"));
        SamePatch(export);
    }

    [Fact]
    public void A_clone_the_project_cannot_apply_because_its_base_is_on_a_later_method_is_left_out()
    {
        // The method of the clone comes first (X), so the base has not been applied when the clone's turn comes.
        var export = Export([Simple("M", "X", 0), Simple("N", "A", 0, 1), Simple("M", "B", 5, 2, "A"), Simple("M", "Later", 2, 3)]);

        Assert.Equal(["X", "A", "Later"], export.Names);
        Assert.Contains("another method", export.ReasonOf("B"), StringComparison.Ordinal);
        SamePatch(export);
    }

    [Fact]
    public void A_hook_the_format_has_no_words_for_takes_the_hooks_that_count_it_along()
    {
        var export = Export([Simple("M", "Before", 0), Wide("M", "Wide", 0, 1), Simple("M", "B", 5, 2), Simple("N", "Elsewhere", 5, 3)]);

        Assert.Equal(["Before", "Elsewhere"], export.Names);
        Assert.Contains("Double", export.ReasonOf("Wide"), StringComparison.Ordinal);
        Assert.Contains("'Wide'", export.ReasonOf("B"), StringComparison.Ordinal);
        SamePatch(export);
    }

    [Fact]
    public void The_old_format_leaves_a_csharp_hook_out_and_says_why()
    {
        var export = Export([Simple("M", "Before", 0), Snippet("M", "Snippet", 0, 1), Simple("M", "B", 5, 2), Simple("N", "Elsewhere", 5, 3)]);

        Assert.Equal(["Before", "Elsewhere"], export.Names);
        Assert.Contains("C# source", export.ReasonOf("Snippet"), StringComparison.Ordinal);
        Assert.Contains("'Snippet'", export.ReasonOf("B"), StringComparison.Ordinal);
        SamePatch(export);
    }

    [Theory]
    [InlineData(CSharpHookMode.Insert, true)]
    [InlineData(CSharpHookMode.Replace, false)]
    [InlineData(CSharpHookMode.ReplaceBody, false)]
    public void An_original_index_goes_with_a_left_out_csharp_hook_that_removes_instructions(CSharpHookMode mode, bool stays)
    {
        var export = Export([Snippet("M", "Snippet", 0) with { Mode = mode }, Simple("M", "Mine", 5, 1) with { IndexBase = IndexBase.Original }]);

        Assert.Equal(stays ? ["Mine"] : [], export.Names);
    }

    private static CSharpHook Snippet(string method, string name, int index, int order = 0) =>
        new(new HookId("id-" + name), name, name, null, null, Assembly, "Holder", SignatureOf(method), string.Empty, false, null, null, order, null)
        {
            InjectionIndex = index,
            Source = ["Counter++;"]
        };

    [Fact]
    public void A_clone_of_a_left_out_hook_takes_the_hooks_that_count_it_along()
    {
        var export = Export([Wide("M", "Wide", 0), Simple("N", "Clone", 0, 1, "Wide"), Simple("N", "B", 5, 2)]);

        Assert.Empty(export.Names);
        Assert.Contains("'Wide'", export.ReasonOf("Clone"), StringComparison.Ordinal);
        Assert.Contains("'Clone'", export.ReasonOf("B"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_left_out_hook_that_neither_patcher_applies_takes_nothing_along()
    {
        var retired = Simple("M", "Retired", 0) with { ReturnBehavior = ReturnBehavior.ModifyRefArg };
        var flagged = Wide("M", "FlaggedWide", 0, 1) with { Flagged = true };

        var export = Export([retired, flagged, Simple("M", "B", 5, 2)]);

        Assert.Equal(["B"], export.Names);
        Assert.Equal(2, export.Skipped.Length);
    }

    [Fact]
    public void An_original_index_stays_when_the_hook_before_it_is_left_out()
    {
        var export = Export([Wide("M", "Wide", 0), Simple("M", "Mine", 5, 1) with { IndexBase = IndexBase.Original }]);

        Assert.Equal(["Mine"], export.Names);
        SamePatch(export);
    }

    [Theory]
    [InlineData("branch")]
    [InlineData("removes two")]
    [InlineData("call result")]
    [InlineData("call result, unreadable mapping")]
    [InlineData("local, unreadable mapping")]
    public void An_original_index_goes_with_a_left_out_hook_when_something_else_in_it_counts_the_body(string what)
    {
        HookDefinition mine = what switch
        {
            "branch" => Modify("M", "Mine", 5, 1) with { IndexBase = IndexBase.Original, Instructions = [new InstructionData("br", OpType.Instruction, 9L, false)] },
            "removes two" => Modify("M", "Mine", 5, 1) with { IndexBase = IndexBase.Original, RemoveCount = 2 },
            "call result" => Passing("Mine", 5, "r4", 1) with { IndexBase = IndexBase.Original },

            // The mapping is not read for this return behaviour, so the hook is applied; what it says must not hide the arguments.
            "call result, unreadable mapping" => Passing("Mine", 5, "r4 => junk", 1) with { IndexBase = IndexBase.Original },
            _ => Passing("Mine", 5, "l0 => junk", 1) with { IndexBase = IndexBase.Original }
        };

        // A local counts only behind a hook that may add one.
        var wide = what.StartsWith("local", StringComparison.Ordinal)
            ? Wide("M", "Wide", 0) with { Instructions = [new InstructionData("ldc_r8", OpType.Double, 1.5, false), new InstructionData("stloc_0", OpType.None, null, false)] }
            : Wide("M", "Wide", 0);

        var export = Export([wide, mine]);

        Assert.Empty(export.Names);
        Assert.Contains("'Wide'", export.ReasonOf("Mine"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_clone_below_a_flagged_hook_is_left_out_unless_its_immediate_base_carries_the_flag()
    {
        var export = Export([Simple("M", "A", 0, flagged: true), Simple("M", "B", 3, 1, "A"), Simple("M", "C", 6, 2, "B")]);

        Assert.Equal(["A", "B"], export.Names);
        Assert.Equal("A", export.BaseOf("B"));
        Assert.Contains("'A'", export.ReasonOf("C"), StringComparison.Ordinal);
        SamePatch(export);
    }

    [Fact]
    public void Only_one_clone_can_stay_behind_a_flagged_base()
    {
        var export = Export([Simple("M", "A", 0, flagged: true), Simple("M", "FlaggedClone", 1, 1, "A", flagged: true), Simple("M", "B", 3, 2, "A"), Simple("N", "C", 3, 3, "A")]);

        Assert.Equal(["A", "FlaggedClone", "B"], export.Names);
        Assert.Equal((null, "A"), (export.BaseOf("FlaggedClone"), export.BaseOf("B")));
        Assert.Contains("'A'", export.ReasonOf("C"), StringComparison.Ordinal);
        SamePatch(export);
    }

    [Fact]
    public void A_clone_held_back_on_another_method_does_not_move_the_hooks_above_its_flagged_base()
    {
        // Read back, the chain A, Flag, Held would be placed where Held is listed, behind B.
        var export = Export([Simple("N", "A", 5), Simple("N", "Flag", 1, 1, "A", flagged: true), Simple("M", "Held", 5, 3, "Flag"), Simple("N", "Last", 1, 4)], [Simple("N", "B", 3)]);

        Assert.Empty(export.Skipped);
        Assert.Equal((null, "Flag"), (export.BaseOf("Flag"), export.BaseOf("Held")));
        SamePatch(export);
    }

    [Fact]
    public void A_cycle_of_base_hooks_is_left_out()
    {
        var export = Export([Simple("M", "A", 0, 0, "C", flagged: true), Simple("M", "B", 3, 1, "A"), Simple("M", "C", 6, 2, "B"), Simple("M", "D", 1, 3)]);

        Assert.Equal(["D"], export.Names);
        Assert.All(export.Skipped, static d => Assert.Contains("cycle", d.Message, StringComparison.Ordinal));
        SamePatch(export);
    }

    [Fact]
    public void A_clone_of_a_hook_that_is_switched_off_is_patched_alone_as_in_the_project()
    {
        var a = Simple("M", "A", 0);

        var export = Export([a, Simple("M", "B", 5, 1), Simple("M", "C", 7, 2, "A")], [a with { Disabled = true }]);

        Assert.Equal(["B", "C"], export.Names);
        Assert.Empty(export.Diagnostics);
        SamePatch(export);
    }

    [Theory]
    [InlineData("argument")]
    [InlineData("remove count")]
    [InlineData("operand")]
    [InlineData("removed target")]
    public void A_hook_this_patcher_refuses_but_the_old_one_applies_is_left_out(string what)
    {
        HookDefinition bad = what switch
        {
            "argument" => Simple("M", "Bad", 0) with { ArgumentBehavior = ArgumentBehavior.UseArgumentString, ArgumentString = "this, 1" },
            "remove count" => Modify("M", "Bad", 0) with { RemoveCount = -1 },
            "operand" => Modify("M", "Bad", 0) with { Instructions = [new InstructionData("ldc_i4", OpType.Int32, null, false), new InstructionData("pop", OpType.None, null, false)] },
            _ => Modify("M", "Bad", 3) with { RemoveCount = 2, Instructions = [new InstructionData("br", OpType.Instruction, 4L, false)] }
        };

        var export = Export([bad, Simple("M", "B", 5, 1)]);

        Assert.Equal(["B"], export.Names);
        Assert.Contains("does not apply", export.ReasonOf("Bad"), StringComparison.Ordinal);
    }

    [Fact]
    public void An_assembly_name_that_differs_in_case_is_written_as_the_file_names_the_assembly()
    {
        // The old patcher compares the two names with ==.
        var export = Export([Simple("M", "A", 0)], [Simple("M", "B", 4) with { AssemblyName = "game.dll" }]);

        Assert.All(export.Hooks, static h => Assert.Equal(Assembly, h.AssemblyName));
        Assert.Equal(2, export.Hooks.Length);
    }

    // ---------------------------------------------------------------- results a chain of hooks shares

    private static SimpleHook Passing(string name, int index, string arguments, int order = 0, string? baseHook = null, bool flagged = false) =>
        Simple("M", name, index, order, baseHook, flagged) with { ArgumentBehavior = ArgumentBehavior.UseArgumentString, ArgumentString = arguments };

    [Theory]
    [InlineData("r3", "r3")]
    [InlineData("this, r3.Length", "R3")]
    [InlineData("r0", "r1")] // both are the first instruction
    [InlineData("r3 => nothing", "r3")] // the mapping is ignored, the arguments are not
    public void A_clone_that_names_a_result_its_base_names_is_written_without_the_link(string first, string second)
    {
        var export = Export([Passing("A", 5, first), Passing("B", 7, second, 1, "A")]);

        Assert.Equal(["A", "B"], export.Names);
        Assert.Null(export.BaseOf("B"));
        Assert.Empty(export.Skipped);
        var note = Assert.Single(export.Diagnostics);
        Assert.Equal((DiagnosticCodes.LegacyExportCloneUnlinked, Severity.Info), (note.Code, note.Severity));
        Assert.Contains("'B'", note.Message, StringComparison.Ordinal);
        SamePatch(export);
    }

    [Fact]
    public void A_clone_that_names_a_result_of_a_hook_further_up_is_written_without_its_link()
    {
        var export = Export([Passing("A", 5, "r3"), Simple("M", "B", 7, 1, "A"), Passing("C", 9, "r3", 2, "B")]);

        Assert.Equal(("A", null), (export.BaseOf("B"), export.BaseOf("C")));
        Assert.Empty(export.Skipped);
        SamePatch(export);
    }

    [Fact]
    public void Without_the_link_the_base_is_listed_where_the_project_applies_it()
    {
        // The project moves a base behind the hooks up to its clone; only the link makes the old patcher do that.
        var export = Export([Passing("A", 5, "r3"), Simple("M", "X", 1, 1), Passing("B", 9, "r3", 2, "A")]);

        Assert.Equal(["X", "A", "B"], export.Names);
        Assert.Null(export.BaseOf("B"));
        SamePatch(export);
    }

    [Theory]
    [InlineData("other result")]
    [InlineData("not from the string")]
    [InlineData("flagged base")]
    [InlineData("flagged clone")]
    public void A_link_no_result_is_shared_through_is_kept(string what)
    {
        var (first, second) = what switch
        {
            "other result" => (Passing("A", 5, "r3"), Passing("B", 7, "r4", 1, "A")),
            "not from the string" => (Passing("A", 5, "r3"), Passing("B", 7, "r3", 1, "A") with { ArgumentBehavior = ArgumentBehavior.All }),

            // The old patcher never weaves these two together.
            "flagged base" => (Passing("A", 5, "r3", flagged: true), Passing("B", 7, "r3", 1, "A")),
            _ => (Passing("A", 5, "r3"), Passing("B", 7, "r3", 1, "A", flagged: true))
        };

        var export = Export([first, second]);

        Assert.Equal("A", export.BaseOf("B"));
        Assert.Empty(export.Diagnostics);
    }

    [WindowsOnlyFact]
    public async Task The_old_patcher_passes_a_clone_the_result_of_its_own_call()
    {
        LegacyRunner.Build();
        const string game = "public class Holder { public int F; public string Value() { return \"x\"; } public object M() { F = Value().Length; return F; } }";
        var signature = PatchEngineFixture.Signature("M", returnType: "System.Object");
        // r4 is the call of Value(); both hooks go between the two statements.
        var first = Passing("A", 8, "r4") with { Signature = signature, ReturnBehavior = ReturnBehavior.ExitWhenValidType };
        var project = Merge(ProjectOf([[first, Passing("B", 19, "r4", 1, "A") with { Signature = signature }]]));
        var export = OpjV1Writer.WriteWithDiagnostics(project);

        using var scratch = new TempDirectory();
        var folder = scratch.Combine("game");
        Directory.CreateDirectory(folder);
        var store = PatchEngineFixture.Store((Assembly, game));
        foreach (var (name, content) in store.Files())
        {
            await File.WriteAllBytesAsync(Path.Combine(folder, name), content, TestContext.Current.CancellationToken);
        }

        var opj = scratch.Combine("export.opj");
        await File.WriteAllBytesAsync(opj, export.Content, TestContext.Current.CancellationToken);
        var run = LegacyRunner.Execute(opj, folder, Path.Combine(folder, "Oxide.Core.dll"));
        Assert.Contains("Saving assembly", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Failed", run.Output, StringComparison.Ordinal);
        await PatchEngineFixture.Run(PatchEngineFixture.Engine(), project, store);

        using var old = AssemblyDefinition.ReadAssembly(new MemoryStream(await File.ReadAllBytesAsync(Path.Combine(folder, Assembly), TestContext.Current.CancellationToken)));
        using var patched = store.Assembly(Assembly);
        Assert.Equal(Dump(patched), Dump(old));

        static string Dump(AssemblyDefinition assembly) => IlAssert.Dump(assembly.MainModule.GetType("Holder").Methods.Single(static m => m.Name == "M"));
    }

    // ---------------------------------------------------------------- shapes nobody thought of

    [Fact]
    public void Random_projects_patch_the_same_from_the_file()
    {
        var skipped = 0;
        var written = 0;
        for (var seed = 0; seed < 5000; seed++)
        {
            var export = Export(ProjectOf(RandomLayers(new Random(seed), "H", ["M", "N"])));
            if (Difference(export) is { } difference)
            {
                Assert.Fail($"seed {seed.ToString(CultureInfo.InvariantCulture)}: {difference}\n{Describe(export)}");
            }

            // The rules found everything themselves; the check of the finished file had nothing to add.
            Assert.False(
                export.Skipped.Any(static d => d.Message.Contains("the exported file would not", StringComparison.Ordinal) || d.Message.Contains("does not read back", StringComparison.Ordinal)),
                $"seed {seed.ToString(CultureInfo.InvariantCulture)}\n{Describe(export)}");
            skipped += export.Skipped.Length;
            written += export.Hooks.Length;
        }

        // Both kinds of outcome were tried, and most of what a project holds can be said.
        Assert.InRange(skipped, 1000, written / 2);
    }

    [Fact]
    public void Random_projects_of_what_the_format_can_say_are_written_whole()
    {
        for (var seed = 0; seed < 2000; seed++)
        {
            var export = Export(ProjectOf(RandomLayers(new Random(seed), "H", ["M", "N"], plain: true)));

            Assert.True(export.Skipped.Length == 0, $"seed {seed.ToString(CultureInfo.InvariantCulture)}\n{Describe(export)}");
            Assert.True(Difference(export) is null, $"seed {seed.ToString(CultureInfo.InvariantCulture)}: {Difference(export)}\n{Describe(export)}");
        }
    }

    private static string Describe(Exported export)
    {
        static string One(HookDefinition h) => $"{h.Name}{(h.Flagged ? "!" : string.Empty)} {h.GetType().Name} {h.Signature.Name}@{(HookOrdering.TryGetPosition(h, out var i, out var b) ? i : -1)} {b} base {h.BaseHookName}";
        var text = new StringBuilder("project:\n");
        text.AppendJoin('\n', export.Project.Manifests.Single().Hooks.Select(static h => One(h.Hook))).Append("\nfile:\n");

        return text.AppendJoin('\n', export.Hooks.Select(One)).Append('\n').AppendJoin('\n', export.Diagnostics.Select(static d => d.Message)).ToString();
    }

    // ---------------------------------------------------------------- the check of the finished file

    private static Dictionary<HookDefinition, string> Check(HookDefinition[] hooks, Func<string, string> edit)
    {
        var project = Merge(ProjectOf([[.. hooks]]));
        var merged = project.Manifests.Single().Hooks.Select(static h => h.Hook).ToList();
        var arrangement = OpjV1Arrangement.Of(hooks, merged, new Dictionary<HookDefinition, string>(ReferenceEqualityComparer.Instance));
        var content = Encoding.UTF8.GetBytes(edit(Encoding.UTF8.GetString(OpjV1Writer.Write(project))));

        return OpjV1SelfCheck.Differences(content, [(Assembly, arrangement)]);
    }

    [Fact]
    public void A_finished_file_that_is_right_passes_the_check() =>
        Assert.Empty(Check([Simple("M", "A", 1), Simple("M", "B", 5, 1, "A"), Modify("N", "C", 2, 2)], static text => text));

    [Theory]
    [InlineData("\"InjectionIndex\": 5", "\"InjectionIndex\": 6", "B")]
    [InlineData("\"Operand\": \"C\"", "\"Operand\": \"D\"", "C")]
    [InlineData("\"Type\": \"Modify\"", "\"Type\": \"Other\"", "C")]
    [InlineData("\"BaseHookName\": \"A\"", "\"BaseHookName\": \"C\"", "B")]
    public void A_hook_that_does_not_read_back_the_same_is_found(string from, string to, string hook) =>
        Assert.Equal([hook], Check([Simple("M", "A", 1), Simple("M", "B", 5, 1, "A"), Modify("N", "C", 2, 2)], text => text.Replace(from, to, StringComparison.Ordinal)).Keys.Select(static h => h.Name));

    [Fact]
    public void A_method_whose_hooks_are_applied_in_another_order_is_found()
    {
        HookDefinition[] hooks = [Simple("M", "A", 1), Simple("M", "B", 5, 1), Simple("N", "C", 2, 2)];

        var wrong = Check(hooks, _ => Encoding.UTF8.GetString(OpjV1Writer.Write(Merge(ProjectOf([[hooks[1] with { Order = 0 }, hooks[0] with { Order = 1 }, hooks[2]]])))));

        Assert.Equal(["A", "B"], wrong.Keys.Select(static h => h.Name).Order(StringComparer.Ordinal));
        Assert.All(wrong.Values, static reason => Assert.Contains("Holder::M", reason, StringComparison.Ordinal));
    }

    [Fact]
    public void A_hook_the_file_cannot_give_back_is_left_out_with_what_counts_it()
    {
        // Half a surrogate pair has no UTF-8 form.
        var export = Export([Simple("M", "A", 1) with { HookName = "On\ud800" }, Simple("M", "B", 5, 1), Simple("N", "C", 2, 2)]);

        Assert.Equal(["C"], export.Names);
        Assert.Contains("read back", export.ReasonOf("A"), StringComparison.Ordinal);
        Assert.Contains("'A'", export.ReasonOf("B"), StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- the old patcher itself

    [WindowsOnlyFact]
    public async Task The_old_patcher_makes_of_the_file_what_this_one_makes_of_the_project()
    {
        LegacyRunner.Build();

        // One assembly with two methods per random project, so that one run of the tool answers for all of them.
        const int projects = 150;
        var layers = new List<List<HookDefinition>> { new(), new(), new() };
        var source = new StringBuilder("public class Holder { public int Counter; ");
        for (var seed = 0; seed < projects; seed++)
        {
            var id = seed.ToString(CultureInfo.InvariantCulture);
            string[] methods = ["M" + id, "N" + id];
            foreach (var method in methods)
            {
                source.Append("public void ").Append(method).Append("(int a) { ").Insert(source.Length, "Counter += a; ", 12).Append("} ");
            }

            var shape = RandomLayers(new Random(seed), "H" + id + "_", methods);
            for (var l = 0; l < shape.Count; l++)
            {
                layers[l].AddRange(shape[l].Select(h => h with { Order = h.Order + (seed * 10) }));
            }
        }

        var game = source.Append('}').ToString();
        var project = Merge(ProjectOf(layers));
        var export = OpjV1Writer.WriteWithDiagnostics(project);

        using var scratch = new TempDirectory();
        var folder = scratch.Combine("game");
        Directory.CreateDirectory(folder);
        var store = PatchEngineFixture.Store((Assembly, game));
        foreach (var (name, content) in store.Files())
        {
            await File.WriteAllBytesAsync(Path.Combine(folder, name), content, TestContext.Current.CancellationToken);
        }

        var opj = scratch.Combine("export.opj");
        await File.WriteAllBytesAsync(opj, export.Content, TestContext.Current.CancellationToken);
        var run = LegacyRunner.Execute(opj, folder, Path.Combine(folder, "Oxide.Core.dll"));
        Assert.Contains("Saving assembly", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Failed", run.Output, StringComparison.Ordinal);

        var reread = PatchEngineFixture.Store((Assembly, game));
        await PatchEngineFixture.Run(PatchEngineFixture.Engine(), Merge(LegacyOpjReader.Read(export.Content).Project!), reread);
        await PatchEngineFixture.Run(PatchEngineFixture.Engine(), project, store);

        using var old = AssemblyDefinition.ReadAssembly(new MemoryStream(await File.ReadAllBytesAsync(Path.Combine(folder, Assembly), TestContext.Current.CancellationToken)));
        var oldBodies = Bodies(old);
        var fileBodies = Bodies(reread.Assembly(Assembly));
        var projectBodies = Bodies(store.Assembly(Assembly));
        var skipped = export.Diagnostics.Where(static d => d.Code == DiagnosticCodes.LegacyExportHookSkipped).Select(static d => d.Hook!.Value).ToHashSet();
        var touched = project.Manifests.Single().Hooks.Where(h => skipped.Contains(h.Hook.Id)).Select(static h => h.Hook.Signature.Name).ToHashSet(StringComparer.Ordinal);
        Assert.All(oldBodies, body => Assert.Equal(body.Value, fileBodies[body.Key]));

        // Where nothing was left out the file is the whole project.
        var whole = oldBodies.Where(b => !touched.Contains(b.Key)).ToList();
        Assert.All(whole, body => Assert.Equal(body.Value, projectBodies[body.Key]));
        Assert.True(whole.Count(b => b.Value.Contains("CallHook", StringComparison.Ordinal)) > projects / 2, "too few methods were compared with the project");
    }

    private static Dictionary<string, string> Bodies(AssemblyDefinition assembly) =>
        assembly.MainModule.GetType("Holder").Methods.Where(static m => m.HasParameters).ToDictionary(static m => m.Name, IlAssert.Dump, StringComparer.Ordinal);

    // ---------------------------------------------------------------- real data

    [Fact]
    public void The_fixed_Rust_project_exports_whole_and_in_its_own_order()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_FIXED");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "OXIDE_TEST_RUST_FIXED is not set");
        var (project, diagnostics) = LegacyOpjReader.Read(File.ReadAllBytes(path!));
        Assert.NotNull(project);

        var result = OpjV1Writer.WriteWithDiagnostics(Merge(project));

        Assert.Empty(diagnostics);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(project, LegacyOpjReader.Read(result.Content).Project);
    }
}
