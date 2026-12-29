using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// What the delete bar says.
/// </summary>
public sealed class HookDeletionTests : IDisposable
{
    private const string _nothing = "No other hook builds on it.";
    private const string _one = " Its injection index counts the instructions this hook adds: check where it lands.";
    private const string _several = " Their injection indexes count the instructions this hook adds: check where they land.";

    private readonly TempDirectory _temp = new();
    private int _folder;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private async Task<string> DescribeAsync(Project project, HookDefinition hook)
    {
        var folder = (++_folder).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var session = await EditorCorpus.OpenAsync(_temp, project, folder, Token);

        return HookDeletion.Describe(session, hook.Id);
    }

    private static SimpleHook Modified(string name, string? baseName = null, int order = 1) =>
        HookChains.On(name, baseName, order) with { IndexBase = IndexBase.Modified };

    [Fact]
    public async Task Without_the_Initialize_Oxide_hook_the_game_never_loads_Oxide()
    {
        var initialize = EditorCorpus.InitOxide("InitOxide", EditorCorpus.Main, "BasePlayer", EditorCorpus.Init);
        var second = EditorCorpus.InitOxide("InitOxideAgain", EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt);

        Assert.Equal(_nothing + " Without it the patched game never loads Oxide.", await DescribeAsync(HookChains.Project(initialize), initialize));

        // Another one still loads it.
        Assert.Equal(_nothing, await DescribeAsync(HookChains.Project(initialize, second), initialize));
    }

    [Fact]
    public async Task A_hook_nothing_builds_on_says_so()
    {
        var chain = HookChains.Chain(2);

        Assert.Equal(_nothing, await DescribeAsync(HookChains.Project(chain), chain[1]));
    }

    [Fact]
    public async Task One_later_hook_stays_and_builds_on_the_one_before()
    {
        var chain = HookChains.Chain(3);

        Assert.Equal("The hook after it stays and will build on A.", await DescribeAsync(HookChains.Project(chain), chain[1]));
    }

    [Fact]
    public async Task Of_two_later_hooks_the_next_one_builds_on_the_one_before()
    {
        var chain = HookChains.Chain(4);

        Assert.Equal("The 2 hooks after it stay and the next one will build on A.", await DescribeAsync(HookChains.Project(chain), chain[1]));
    }

    [Fact]
    public async Task After_the_first_of_a_chain_the_next_one_becomes_the_first()
    {
        var two = HookChains.Chain(2);
        var three = HookChains.Chain(3);

        Assert.Equal("The hook after it stays, and B becomes the first.", await DescribeAsync(HookChains.Project(two), two[0]));
        Assert.Equal("The 2 hooks after it stay, and B becomes the first.", await DescribeAsync(HookChains.Project(three), three[0]));
    }

    [Fact]
    public async Task Two_hooks_that_build_on_it_are_both_told_of()
    {
        var a = HookChains.On("A");
        var b = HookChains.On("B", "A", 1);
        var c = HookChains.On("C", "B", 2);
        var d = HookChains.On("D", "B", 3);

        Assert.Equal("The 2 hooks after it stay and will build on A.", await DescribeAsync(HookChains.Project(a, b, c, d), b));
        Assert.Equal("The 2 hooks after it stay, and C and D become the first.", await DescribeAsync(HookChains.Project(b with { BaseHookName = null }, c, d), b));
    }

    [Fact]
    public async Task An_override_says_which_version_applies_again()
    {
        var chain = HookChains.Chain(2);
        var changed = ((SimpleHook)chain[0]) with { InjectionIndex = 9 };

        Assert.Equal(
            "Only the version in custom.opj is removed. The one in rust.opj applies again.",
            await DescribeAsync(HookChains.Project(chain, [changed]), changed));
    }

    private const string _again = "Only the version in custom.opj is removed. The one in rust.opj applies again.";

    [Fact]
    public async Task An_override_that_is_not_applied_brings_back_instructions_a_later_hook_counts()
    {
        var first = HookChains.On("A");
        var later = Modified("B");
        var off = first with { Disabled = true };
        var flagged = first with { Flagged = true };

        Assert.Equal(_again + _one, await DescribeAsync(HookChains.Project([first, later], [off]), off));
        Assert.Equal(_again + _one, await DescribeAsync(HookChains.Project([first, later], [flagged]), flagged));
        Assert.Equal(_again + _several, await DescribeAsync(HookChains.Project([first, later, Modified("C", order: 2)], [off]), off));

        // Nothing comes back that is applied: the version underneath is off too.
        Assert.Equal(_again, await DescribeAsync(HookChains.Project([off, later], [flagged]), flagged));
    }

    [Fact]
    public async Task An_override_warns_only_when_the_version_underneath_changes_the_body_differently()
    {
        var first = HookChains.On("A");
        var later = Modified("B");
        var described = first with { Description = "The same code, described.", Category = "Player", HookName = "OnOther" };
        var moved = first with { InjectionIndex = first.InjectionIndex + 1 };

        Assert.Equal(_again, await DescribeAsync(HookChains.Project([first, later], [described]), described));
        Assert.Equal(_again + _one, await DescribeAsync(HookChains.Project([first, later], [moved]), moved));
    }

    [Fact]
    public async Task One_later_hook_that_counts_the_added_instructions_is_named_to_check()
    {
        var first = HookChains.On("A");

        // It does not build on the deleted hook: it is only applied after it, to the same method.
        Assert.Equal(_nothing + _one, await DescribeAsync(HookChains.Project(first, Modified("B")), first));
        Assert.Equal(
            "The hook after it stays, and B becomes the first." + _one,
            await DescribeAsync(HookChains.Project(first, Modified("B", "A")), first));
    }

    [Fact]
    public async Task Several_such_hooks_are_named_in_the_plural()
    {
        var first = HookChains.On("A");

        Assert.Equal(_nothing + _several, await DescribeAsync(HookChains.Project(first, Modified("B"), Modified("C", order: 2)), first));
    }

    [Fact]
    public async Task A_hook_that_only_removes_instructions_changes_the_body_too()
    {
        var removing = EditorCorpus.Modify("M", EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt) with { Instructions = [], RemoveCount = 1, IndexBase = IndexBase.Original };

        Assert.Equal(_nothing + _one, await DescribeAsync(HookChains.Project(removing, Modified("B")), removing));
    }

    [Fact]
    public async Task No_warning_when_no_later_hook_counts_what_the_deleted_one_adds()
    {
        var first = HookChains.On("A");
        var later = Modified("B");
        var elsewhere = EditorCorpus.Simple("E", EditorCorpus.Main, "BasePlayer", EditorCorpus.Init) with { Order = 2 };
        var empty = EditorCorpus.Modify("M", EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt) with { Instructions = [], IndexBase = IndexBase.Original };

        // The later hook counts the original body, is not applied, or is on another method.
        Assert.Equal(_nothing, await DescribeAsync(HookChains.Project(first, later with { IndexBase = IndexBase.Original }), first));
        Assert.Equal(_nothing, await DescribeAsync(HookChains.Project(first, later with { Disabled = true }), first));
        Assert.Equal(_nothing, await DescribeAsync(HookChains.Project(first, later with { Flagged = true }), first));
        Assert.Equal(_nothing, await DescribeAsync(HookChains.Project(first, elsewhere), first));

        // The deleted hook adds nothing.
        Assert.Equal(_nothing, await DescribeAsync(HookChains.Project(empty, later), empty));
        Assert.Equal(_nothing, await DescribeAsync(HookChains.Project(first with { Disabled = true }, later), first));
        Assert.Equal(_nothing, await DescribeAsync(HookChains.Project(first with { Flagged = true }, later), first));

        // The later hook is applied before the deleted one.
        var second = HookChains.On("Z", order: 5);
        Assert.Equal(_nothing, await DescribeAsync(HookChains.Project(second, later), second));
    }

    [Fact]
    public async Task A_hook_that_a_flag_holds_back_today_is_named_to_check_when_the_flagged_one_goes()
    {
        var first = HookChains.On("A") with { Flagged = true };

        Assert.Equal(
            "The hook after it stays, and B becomes the first." + _one,
            await DescribeAsync(HookChains.Project(first, Modified("B", "A")), first));
    }

    [Fact]
    public async Task An_unknown_id_throws()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ct: Token);

        Assert.Throws<ArgumentException>(() => HookDeletion.Describe(session, new HookId("nothing")));
    }
}
