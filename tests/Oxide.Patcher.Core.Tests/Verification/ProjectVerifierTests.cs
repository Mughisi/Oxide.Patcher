using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Verification;

/// <summary>
/// Verification of a project against the assemblies in a folder: what is flagged, why, and what is only reported.
/// </summary>
public sealed class ProjectVerifierTests
{
    private const string _vanilla = """
        public class Game
        {
            public void Removed() { }
            public void Exposed() { }
            public int Body(int x) { return x + 1; }
            public void Params(int x) { }
            public void Same() { }
        }
        public class Vanishing { public void M() { } }
        """;

    private const string _updated = """
        public class Game
        {
            internal void Exposed() { }
            public int Body(int x) { return x + 2; }
            public void Params(long x) { }
            public void Same() { }
        }
        """;

    private const string _targets = """
        public class Target
        {
            public int Field1;
            private int Hidden;
            public int Prop { get; set; }
            public void Meth(int a) { }
        }
        public class Other { }
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string HashOf(byte[] image, string type, string method)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image));

        return MethodHasher.Hash(assembly.MainModule.GetType(type).Methods.Single(m => m.Name == method));
    }

    private static string IntHash(byte[] image)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image));

        return MethodHasher.Hash(assembly.MainModule.GetType("Conv").Methods.Single(m => m.ReturnType.FullName == "System.Int32"));
    }

    private static SimpleHook Hook(string assembly, string type, MethodSignature signature, string name, string hash, string? baseHook = null) =>
        Simple(assembly, type, signature, name, baseHook: baseHook) with { MsilHash = hash };

    private static Task<VerificationReport> Verify(ResolvedProject project, IAssemblySource source, IProgress<PatchProgress>? progress = null, ProjectVerifier? verifier = null) =>
        (verifier ?? new ProjectVerifier()).VerifyAsync(project, source, progress, Token);

    private static Dictionary<string, FlagKind> Flags(VerificationReport report) =>
        report.Flagged.ToDictionary(f => $"{f.ItemKind}:{f.Name}", f => f.Kind);

    [Fact]
    public async Task Verify_flags_method_removed_signature_changed_body_changed_assembly_missing_type_removed()
    {
        var before = CorpusCompiler.Compile(_vanilla, "Game");
        var store = Store(("Game.dll", _updated));
        var hooks = new[]
        {
            Hook("Game.dll", "Game", Signature("Removed"), "Removed", HashOf(before, "Game", "Removed")),
            Hook("Game.dll", "Game", Signature("Exposed"), "Exposed", HashOf(before, "Game", "Exposed")),
            Hook("Game.dll", "Game", Signature("Params", parameters: "System.Int32"), "Params", HashOf(before, "Game", "Params")),
            Hook("Game.dll", "Game", Signature("Body", returnType: "System.Int32", parameters: "System.Int32"), "Body", HashOf(before, "Game", "Body")),
            Hook("Game.dll", "Vanishing", Signature("M"), "Vanishing", HashOf(before, "Vanishing", "M")),
            Hook("Game.dll", "Game", Signature("Same"), "Same", HashOf(before, "Game", "Same")),
            Hook("Gone.dll", "Anything", Signature("Run"), "Missing", "hash"),
        };
        var project = Project(Manifest("Game.dll", hooks[..6]), Manifest("Gone.dll", hooks[6..]));

        var report = await Verify(project, store);

        var flags = Flags(report);
        Assert.Equal(FlagKind.MethodRemoved, flags["Hook:Removed"]);
        Assert.Equal(FlagKind.SignatureChanged, flags["Hook:Exposed"]);
        Assert.Equal(FlagKind.SignatureChanged, flags["Hook:Params"]);
        Assert.Equal(FlagKind.BodyChanged, flags["Hook:Body"]);
        Assert.Equal(FlagKind.TypeRemoved, flags["Hook:Vanishing"]);
        Assert.Equal(FlagKind.AssemblyMissing, flags["Hook:Missing"]);
        Assert.Equal(6, report.Flagged.Length);
        Assert.False(report.IsClean);

        // The reasons are readable and keep the legacy wording where legacy had it.
        Assert.StartsWith("Referenced method no longer exists", report.Flagged.Single(f => f.Name == "Removed").Text, StringComparison.Ordinal);
        Assert.StartsWith("Referenced method has changed", report.Flagged.Single(f => f.Name == "Body").Text, StringComparison.Ordinal);
        Assert.StartsWith("Assembly no longer exists", report.Flagged.Single(f => f.Name == "Missing").Text, StringComparison.Ordinal);
        Assert.Equal("Gone.dll", report.Flagged.Single(f => f.Name == "Missing").AssemblyName);
        Assert.All(report.Flagged, f => Assert.Equal(FlaggedItemKinds.Hook, f.ItemKind));
    }

    [Fact]
    public async Task Hooks_whose_method_is_unchanged_are_not_flagged()
    {
        var image = CorpusCompiler.Compile(_vanilla, "Game");
        var store = Store(("Game.dll", _vanilla));
        var project = Project(Manifest("Game.dll", [
            Hook("Game.dll", "Game", Signature("Removed"), "A", HashOf(image, "Game", "Removed")),
            Hook("Game.dll", "Game", Signature("Body", returnType: "System.Int32", parameters: "System.Int32"), "B", HashOf(image, "Game", "Body")),
            Hook("Game.dll", "Game", Signature("Same"), "C", HashOf(image, "Game", "Same")),
        ]));

        var report = await Verify(project, store);

        Assert.True(report.IsClean);
        Assert.Empty(report.Flagged);
        Assert.Empty(report.Diagnostics);
    }

    [Fact]
    public async Task A_hook_whose_stored_return_type_is_stale_resolves_and_is_reported_as_information_not_flagged()
    {
        // The 13 real Rust hooks of this kind store void, the method returns bool; the body is the one that was hashed.
        var image = CorpusCompiler.Compile("public class Game { public bool Check(int x) { return x > 0; } }", "Game");
        var store = Store(("Game.dll", "public class Game { public bool Check(int x) { return x > 0; } }"));
        var stale = Hook("Game.dll", "Game", Signature("Check", returnType: "System.Void", parameters: "System.Int32"), "Stale", HashOf(image, "Game", "Check"));

        var report = await Verify(Project(Manifest("Game.dll", [stale])), store);

        Assert.True(report.IsClean);
        var info = Assert.Single(report.Diagnostics);
        Assert.Equal(DiagnosticCodes.HookReturnTypeChanged, info.Code);
        Assert.Equal(Severity.Info, info.Severity);
        Assert.Equal(stale.Id, info.Hook);
        Assert.Contains("System.Void", info.Message, StringComparison.Ordinal);
        Assert.Contains("System.Boolean", info.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stale_return_type_and_a_changed_body_flags_only_the_body()
    {
        var store = Store(("Game.dll", "public class Game { public bool Check(int x) { return x > 1; } }"));
        var stale = Hook("Game.dll", "Game", Signature("Check", returnType: "System.Void", parameters: "System.Int32"), "Stale", "old hash");

        var report = await Verify(Project(Manifest("Game.dll", [stale])), store);

        Assert.Equal(FlagKind.BodyChanged, Assert.Single(report.Flagged).Kind);
        Assert.Contains(report.Diagnostics, d => d.Code == DiagnosticCodes.HookReturnTypeChanged);
    }

    [Fact]
    public async Task Verify_covers_Type_modifiers_and_missing_targets_do_not_throw()
    {
        var store = Store(("Game.dll", _targets));
        ModifierDefinition Modifier(ModifierType type, string typeName, string name, Exposure[] exposure, string fullTypeName = "System.Int32", params string[] parameters) =>
            new($"{typeName}::{name}", "Game.dll", typeName, type, [Exposure.Public], new ModifierSignature([.. exposure], name, fullTypeName, [.. parameters]), string.Empty, false, null);

        var project = Project(
            Manifest(
                "Game.dll",
                modifiers:
                [
                    Modifier(ModifierType.Field, "Target", "Field1", [Exposure.Public]),
                    Modifier(ModifierType.Field, "Target", "Hidden", [Exposure.Public]),
                    Modifier(ModifierType.Field, "Target", "Gone", [Exposure.Private]),
                    Modifier(ModifierType.Property, "Target", "Prop", [Exposure.Public, Exposure.Public]),
                    Modifier(ModifierType.Property, "Target", "NoProp", [Exposure.Public, Exposure.Null]),
                    Modifier(ModifierType.Method, "Target", "Meth", [Exposure.Public], "System.Void", "System.Int32"),
                    Modifier(ModifierType.Method, "Target", "Meth2", [Exposure.Public], "System.Void", "System.Int32"),
                    Modifier(ModifierType.Method, "Target", "Meth", [Exposure.Public], "System.Void", "System.Int64"),
                    Modifier(ModifierType.Type, "Other", "Other", [Exposure.Private], "Other"),
                    Modifier(ModifierType.Type, "Vanished", "Vanished", [Exposure.Private], "Vanished"),
                    Modifier(ModifierType.Field, "Vanished", "F", [Exposure.Public]),
                ],
                fields:
                [
                    Field("Game.dll", "Target", "Added", "System.Runtime|System.Int32"),
                    Field("Game.dll", "Target", "Field1", "System.Runtime|System.Int32"),
                    Field("Game.dll", "Vanished", "Added", "System.Runtime|System.Int32"),
                ]),
            Manifest("Gone.dll", modifiers: [Modifier(ModifierType.Type, "Any", "Any", [Exposure.Private]) with { AssemblyName = "Gone.dll" }], fields: [Field("Gone.dll", "Any", "F", "System.Runtime|System.Int32")]));

        var report = await Verify(project, store);

        var flags = Flags(report);
        Assert.Equal(
            new Dictionary<string, FlagKind>
            {
                ["Modifier:Target::Hidden"] = FlagKind.SignatureChanged,
                ["Modifier:Target::Meth"] = FlagKind.SignatureChanged,
                ["Modifier:Target::Gone"] = FlagKind.SignatureChanged,
                ["Modifier:Target::NoProp"] = FlagKind.SignatureChanged,
                ["Modifier:Target::Meth2"] = FlagKind.MethodRemoved,
                ["Modifier:Vanished::Vanished"] = FlagKind.TypeRemoved,
                ["Modifier:Vanished::F"] = FlagKind.TypeRemoved,
                ["Field:Target::Field1"] = FlagKind.SignatureChanged,
                ["Field:Vanished::Added"] = FlagKind.TypeRemoved,
                ["Modifier:Any::Any"] = FlagKind.AssemblyMissing,
                ["Field:Any::F"] = FlagKind.AssemblyMissing,
            },
            flags);

        // The Type modifier on the type that exists, the intact field, property and method modifiers and the free new field are clean.
        Assert.DoesNotContain("Modifier:Other::Other", flags.Keys);
        Assert.DoesNotContain("Modifier:Target::Field1", flags.Keys);
        Assert.DoesNotContain("Modifier:Target::Prop", flags.Keys);
        Assert.DoesNotContain("Field:Target::Added", flags.Keys);
        Assert.Equal(11, report.Flagged.Length);
    }

    [Fact]
    public async Task Verify_resolves_methods_with_one_index_pass_per_assembly()
    {
        var store = Store(
            ("Game.dll", "public class Game { public void A() { } public void B() { } public void C() { } public int F; }"),
            ("Second.dll", "public class Other { public void A() { } public void B() { } }"));
        var game = Enumerable.Range(0, 3).Select(i => Hook("Game.dll", "Game", Signature(new[] { "A", "B", "C" }[i]), $"G{i}", "hash")).ToArray();
        var second = Enumerable.Range(0, 2).Select(i => Hook("Second.dll", "Other", Signature(new[] { "A", "B" }[i]), $"S{i}", "hash")).ToArray();
        var project = Project(
            Manifest("Game.dll", game, [Modifier("Game.dll", ModifierType.Field, "Game", "F", Exposure.Public, Exposure.Public)], [Field("Game.dll", "Game", "N", "System.Runtime|System.Int32")]),
            Manifest("Second.dll", second),
            Manifest("Gone.dll", [Hook("Gone.dll", "X", Signature("Y"), "M", "hash")]));
        var constructions = 0;
        var verifier = new ProjectVerifier(assembly =>
        {
            constructions++;

            return new AssemblyIndex(assembly);
        });

        var report = await Verify(project, store, verifier: verifier);

        Assert.Equal(2, constructions); // two assemblies exist; the missing one gets none; hooks, modifiers and fields share the index
        Assert.Equal(5, report.Flagged.Count(f => f.Kind == FlagKind.BodyChanged)); // the stored hash "hash" is wrong for all five hooks
        Assert.Equal(FlagKind.AssemblyMissing, report.Flagged.Single(f => f.AssemblyName == "Gone.dll").Kind);
    }

    [Fact]
    public async Task Clones_of_a_flagged_base_are_reported_as_consequences_not_flagged()
    {
        var image = CorpusCompiler.Compile(_vanilla, "Game");
        var store = Store(("Game.dll", _updated));
        var baseHook = Hook("Game.dll", "Game", Signature("Removed"), "Base", "hash");
        var clone = Hook("Game.dll", "Game", Signature("Same"), "Clone", HashOf(image, "Game", "Same"), baseHook: "Base");
        var grandClone = Hook("Game.dll", "Game", Signature("Same"), "GrandClone", HashOf(image, "Game", "Same"), baseHook: "Clone");
        var orphan = Hook("Game.dll", "Game", Signature("Same"), "Orphan", HashOf(image, "Game", "Same"), baseHook: "NoSuchHook");

        var report = await Verify(Project(Manifest("Game.dll", [baseHook, clone, grandClone, orphan])), store);

        Assert.Equal(["Hook:Base"], Flags(report).Keys);
        var consequences = report.Diagnostics.Where(d => d.Code == DiagnosticCodes.HookBaseFlagged).ToList();
        Assert.Equal([clone.Id, grandClone.Id], consequences.Select(d => d.Hook!.Value));
        Assert.All(consequences, d => Assert.Equal(Severity.Warning, d.Severity));
        Assert.Contains("Base", consequences[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_hook_already_flagged_in_the_project_makes_its_clones_consequences_even_when_it_verifies_clean()
    {
        var image = CorpusCompiler.Compile(_vanilla, "Game");
        var store = Store(("Game.dll", _vanilla));
        var baseHook = Hook("Game.dll", "Game", Signature("Same"), "Base", HashOf(image, "Game", "Same")) with { Flagged = true, FlagReason = "by hand" };
        var clone = Hook("Game.dll", "Game", Signature("Same"), "Clone", HashOf(image, "Game", "Same"), baseHook: "Base");

        var report = await Verify(Project(Manifest("Game.dll", [baseHook, clone])), store);

        Assert.True(report.IsClean); // the verifier flags what it finds; it never unflags or re-flags
        Assert.Equal(clone.Id, Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.HookBaseFlagged).Hook);
    }

    [Fact]
    public async Task An_unreadable_assembly_is_reported_and_nothing_in_it_is_flagged()
    {
        var store = Store(("Game.dll", _vanilla));
        store.Seed("Broken.dll", [1, 2, 3, 4]);
        var project = Project(Manifest("Broken.dll", [Hook("Broken.dll", "T", Signature("M"), "H", "hash")], fields: [Field("Broken.dll", "T", "F", "System.Runtime|System.Int32")]));

        var report = await Verify(project, store);

        Assert.True(report.IsClean);
        Assert.Contains(report.Diagnostics, d => d.Code == DiagnosticCodes.AssemblyUnreadable);
        var skipped = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.AssemblyNotVerified);
        Assert.Equal("Broken.dll", skipped.Assembly);
    }

    [Fact]
    public async Task An_already_patched_assembly_without_a_pristine_copy_is_not_verified_and_not_flagged()
    {
        var store = Store(("Game.dll", "public class Game { public void Run() { } }"));
        var hook = Simple("Game.dll", "Game", Signature("Run"), "Hook");
        var report0 = await Run(Engine(), Project(Manifest("Game.dll", [hook])), store);
        Assert.Equal(0, report0.Problems);
        store.Delete("Game_Original.dll");

        var report = await Verify(Project(Manifest("Game.dll", [hook])), store);

        Assert.True(report.IsClean);
        Assert.Contains(report.Diagnostics, d => d.Code == DiagnosticCodes.AssemblyAlreadyPatched);
        Assert.Contains(report.Diagnostics, d => d.Code == DiagnosticCodes.AssemblyNotVerified);
    }

    [Fact]
    public async Task A_body_that_cannot_be_read_is_reported_and_does_not_stop_the_other_hooks()
    {
        var image = CorpusCompiler.Compile("public class Game { public void Bad() { } public void Good() { } }", "Game");
        var store = Store();
        store.Seed("Game.dll", CorruptFirstOpcode(image, "Game", "Bad"));
        var good = Hook("Game.dll", "Game", Signature("Good"), "Good", HashOf(image, "Game", "Good"));
        var bad = Hook("Game.dll", "Game", Signature("Bad"), "Bad", "hash");

        var report = await Verify(Project(Manifest("Game.dll", [bad, good])), store);

        Assert.True(report.IsClean);
        var problem = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.MethodBodyUnreadable);
        Assert.Equal(bad.Id, problem.Hook);
        Assert.Equal(Severity.Error, problem.Severity);
    }

    [Fact]
    public async Task Verification_does_not_change_the_project_or_the_files()
    {
        var store = Store(("Game.dll", _updated));
        var image = CorpusCompiler.Compile(_vanilla, "Game");
        var project = Project(Manifest("Game.dll", [Hook("Game.dll", "Game", Signature("Body", returnType: "System.Int32", parameters: "System.Int32"), "Body", HashOf(image, "Game", "Body"))]));
        var before = store.Files();
        var hookBefore = project.Manifests[0].Hooks[0].Hook;

        await Verify(project, store);

        Assert.Same(hookBefore, project.Manifests[0].Hooks[0].Hook);
        Assert.False(project.Manifests[0].Hooks[0].Hook.Flagged);
        Assert.Equal(before.Keys.Order(), store.Files().Keys.Order());
        Assert.All(before, f => Assert.Equal(f.Value, store.Files()[f.Key]));
    }

    [Fact]
    public async Task Verification_reports_progress_per_assembly_and_honours_cancellation()
    {
        var store = Store(("Game.dll", _vanilla), ("Second.dll", "public class Other { }"));
        var project = Project(Manifest("Game.dll"), Manifest("Second.dll"));
        var steps = new List<PatchProgress>();

        await Verify(project, store, new SyncProgress(steps.Add));

        Assert.Equal(2, steps.Count);
        Assert.Equal(2, steps[^1].Done);
        Assert.Equal(2, steps[^1].Total);
        Assert.All(steps, s => Assert.Equal(ProjectVerifier.VerifyStage, s.Stage));

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ProjectVerifier().VerifyAsync(project, store, null, cancelled.Token));
    }

    [Fact]
    public async Task Flagged_items_address_their_item_unambiguously_and_carry_the_current_hash()
    {
        var before = CorpusCompiler.Compile(_vanilla, "Game");
        var updated = CorpusCompiler.Compile(_updated, "Game");
        var store = Store(("Game.dll", _updated), ("Over.dll", "public class Target { internal void Over(int a) { } internal void Over(long a) { } }"));
        var body = Hook("Game.dll", "Game", Signature("Body", returnType: "System.Int32", parameters: "System.Int32"), "Body", HashOf(before, "Game", "Body"));
        var removed = Hook("Game.dll", "Game", Signature("Removed"), "Removed", HashOf(before, "Game", "Removed"));
        ModifierDefinition Overload(string parameter) =>
            new("Target::Over", "Over.dll", "Target", ModifierType.Method, [Exposure.Public], new ModifierSignature([Exposure.Public], "Over", "System.Void", [parameter]), string.Empty, false, null);
        var integer = Overload("System.Int32");
        var wide = Overload("System.Int64");
        var field = Field("Over.dll", "Target", "Over", "System.Runtime|System.Int32");
        field = field with { TypeName = "Missing" };

        var report = await Verify(Project(Manifest("Game.dll", [body, removed]), Manifest("Over.dll", modifiers: [integer, wide], fields: [field])), store);

        var bodyItem = report.Flagged.Single(f => f.Name == "Body");
        Assert.Equal(body.Id, bodyItem.Hook);
        Assert.Equal(HashOf(updated, "Game", "Body"), bodyItem.CurrentHash);
        Assert.NotEqual(body.MsilHash, bodyItem.CurrentHash);
        var removedItem = report.Flagged.Single(f => f.Name == "Removed");
        Assert.Equal(removed.Id, removedItem.Hook);
        Assert.Null(removedItem.CurrentHash);
        Assert.Null(bodyItem.Modifier);

        var overloads = report.Flagged.Where(f => f.ItemKind == FlaggedItemKinds.Modifier).ToList();
        Assert.Equal(2, overloads.Count);
        Assert.All(overloads, o => Assert.Equal("Target::Over", o.Name));
        Assert.All(overloads, o => Assert.Null(o.Hook));
        Assert.Equal(integer.Signature, overloads.Single(o => o.Modifier!.Parameters[0] == "System.Int32").Modifier);
        Assert.Equal(wide.Signature, overloads.Single(o => o.Modifier!.Parameters[0] == "System.Int64").Modifier);

        var fieldItem = report.Flagged.Single(f => f.ItemKind == FlaggedItemKinds.Field);
        Assert.Null(fieldItem.Hook);
        Assert.Null(fieldItem.Modifier);
        Assert.Null(fieldItem.CurrentHash);
    }

    [Fact]
    public async Task An_assembly_whose_index_cannot_be_built_is_reported_and_the_other_manifests_still_verify()
    {
        var store = Store(("Game.dll", _vanilla), ("Second.dll", "public class Other { public void A() { } }"));
        var project = Project(
            Manifest("Game.dll", [Hook("Game.dll", "Game", Signature("Same"), "G", "hash")]),
            Manifest("Second.dll", [Hook("Second.dll", "Other", Signature("A"), "S", "hash")]));
        var verifier = new ProjectVerifier(assembly => assembly.Name.Name == "Game" ? throw new InvalidOperationException("corrupt type table") : new AssemblyIndex(assembly));

        var report = await Verify(project, store, verifier: verifier);

        Assert.Equal("S", Assert.Single(report.Flagged).Name); // the stored hash "hash" is wrong, the second assembly was verified
        var problem = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.AssemblyNotVerified);
        Assert.Equal("Game.dll", problem.Assembly);
        Assert.Contains("corrupt type table", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_field_whose_type_no_longer_resolves_is_flagged_and_Oxide_Core_types_are_checked_when_Oxide_Core_is_there()
    {
        var store = Store(("Game.dll", _targets));
        var project = Project(Manifest("Game.dll", fields:
        [
            Field("Game.dll", "Target", "Fine", "System.Runtime|System.Int32"),
            Field("Game.dll", "Target", "Own", "Game|Other"),
            Field("Game.dll", "Target", "Core", "Oxide.Core|Oxide.Core.Interface"),
            Field("Game.dll", "Target", "Generic", "System.Runtime|System.Nullable[System.Runtime|System.Int32]"),
            Field("Game.dll", "Target", "GoneType", "Game|NoSuchType"),
            Field("Game.dll", "Target", "GoneAssembly", "Nowhere|System.Int32"),
            Field("Game.dll", "Target", "GoneArgument", "System.Runtime|System.Nullable[Game|NoSuchType]"),
            Field("Game.dll", "Target", "Malformed", "NoSeparator"),
        ]));

        var report = await Verify(project, store);

        Assert.Equal(
            ["Target::GoneArgument", "Target::GoneAssembly", "Target::GoneType", "Target::Malformed"],
            report.Flagged.Select(f => f.Name).Order(StringComparer.Ordinal));
        Assert.All(report.Flagged, f => Assert.Equal(FlagKind.SignatureChanged, f.Kind));
        Assert.Contains("NoSuchType", report.Flagged.Single(f => f.Name == "Target::GoneType").Text, StringComparison.Ordinal);

        // Without Oxide.Core in the folder a field of an Oxide.Core type cannot be judged: it is not flagged.
        var withoutOxide = new InMemoryAssemblyStore();
        foreach (var file in store.Files().Where(f => f.Key != "Oxide.Core.dll"))
        {
            withoutOxide.Write(file.Key, file.Value);
        }

        var unjudged = await Verify(Project(Manifest("Game.dll", fields: [Field("Game.dll", "Target", "Core", "Oxide.Core|Oxide.Core.Libraries.Covalence.IPlayer")])), withoutOxide);
        Assert.True(unjudged.IsClean);

        // ... and one Info says so, so that "not flagged" does not read as "verified".
        var info = Assert.Single(unjudged.Diagnostics);
        Assert.Equal(DiagnosticCodes.FieldsNotChecked, info.Code);
        Assert.Equal(Severity.Info, info.Severity);
        Assert.StartsWith("1 new field(s) not checked: Oxide.Core.dll not found", info.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Diagnostics, static d => d.Code == DiagnosticCodes.FieldsNotChecked);
    }

    [Fact]
    public async Task A_hook_without_a_stored_hash_is_never_body_checked_and_reported_as_unverified()
    {
        var store = Store(("Game.dll", _vanilla));
        var unhashed = Hook("Game.dll", "Game", Signature("Same"), "Unhashed", string.Empty);
        var hashed = Hook("Game.dll", "Game", Signature("Removed"), "Hashed", HashOf(CorpusCompiler.Compile(_vanilla, "Game"), "Game", "Removed"));

        var report = await Verify(Project(Manifest("Game.dll", [unhashed, hashed])), store);

        Assert.True(report.IsClean);
        var info = Assert.Single(report.Diagnostics);
        Assert.Equal(DiagnosticCodes.HookWithoutHash, info.Code);
        Assert.Equal(Severity.Info, info.Severity);
        Assert.Equal(unhashed.Id, info.Hook);
    }

    [Fact]
    public async Task Overloads_that_differ_only_by_return_type_resolve_by_the_stored_return_type_or_are_flagged_as_ambiguous()
    {
        const string source = "public class Conv { public static explicit operator int(Conv c) { return 1; } public static explicit operator long(Conv c) { return 2; } }";
        var image = CorpusCompiler.Compile(source, "Game");
        var store = Store(("Game.dll", source));
        var integer = Hook("Game.dll", "Conv", Signature("op_Explicit", returnType: "System.Int32", parameters: "Conv"), "Int", IntHash(image));
        var other = Hook("Game.dll", "Conv", Signature("op_Explicit", returnType: "System.String", parameters: "Conv"), "String", "hash");

        var report = await Verify(Project(Manifest("Game.dll", [integer, other])), store);

        var flagged = Assert.Single(report.Flagged);
        Assert.Equal("String", flagged.Name);
        Assert.Equal(FlagKind.SignatureChanged, flagged.Kind);
        Assert.Contains("2 methods now match", flagged.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_disabled_hook_is_skipped()
    {
        var store = Store(("Game.dll", _vanilla));
        var disabled = Hook("Game.dll", "Game", Signature("NoSuchMethod"), "Off", "hash") with { Disabled = true };
        var resolved = new ResolvedProject(
            new Project("Test", "unused", null, []),
            [new ResolvedManifest("Game.dll", [new ResolvedHook(disabled, "base")], [], [])],
            []);

        var report = await Verify(resolved, store);

        Assert.True(report.IsClean);
        Assert.Empty(report.Diagnostics);
    }

    private sealed class SyncProgress(Action<PatchProgress> report) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => report(value);
    }
}
