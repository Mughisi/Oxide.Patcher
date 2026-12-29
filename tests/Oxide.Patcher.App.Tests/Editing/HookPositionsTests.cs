using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// <see cref="HookPositions"/>: what a picked instruction is stored as, and where a stored index is now.
/// </summary>
public sealed class HookPositionsTests
{
    private const string _removed = "An earlier hook removes this instruction.";
    private const string _notApplied = "The earlier hooks cannot be applied, so the picked instruction cannot be counted after them.";

    // The game method has six instructions. One earlier hook inserted three in front of #2 (rows 2 to 4), another removed #4.
    private static MethodPreview Woven { get; } = Preview(changesBody: true, 0, 1, null, null, null, 2, 3, 5);

    // The same rows, with an earlier hook missing from them that a patch run with Oxide.Core would have.
    private static MethodPreview Incomplete { get; } = Woven with { IsIncomplete = true };

    private static MethodPreview Untouched { get; } = Preview(changesBody: false, 0, 1, 2, 3, 4, 5);

    private static HookId Earlier { get; } = HookId.From(EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt, "A");

    private static MethodPreview Preview(bool changesBody, params int?[] originalIndexes)
    {
        ImmutableArray<PreviewRow> rows =
        [
            .. originalIndexes.Select((original, row) => new PreviewRow(new ListedInstruction(row, row, "nop", string.Empty, false, null), original, original is null ? Earlier : null)),
        ];

        return new MethodPreview(rows, 6, [], null, changesBody, null);
    }

    private static (NewHookPlace? Place, string? Reason) At(int index, IndexBase indexBase) => (new NewHookPlace(index, indexBase), null);

    [Fact]
    public void A_moved_hook_keeps_what_it_counts()
    {
        Assert.Equal(At(5, IndexBase.Modified), HookPositions.FromRow(Woven, 5, IndexBase.Modified));
        Assert.Equal(At(2, IndexBase.Original), HookPositions.FromRow(Woven, 5, IndexBase.Original));
    }

    [Theory]
    [InlineData(IndexBase.Modified)]
    [InlineData(IndexBase.Original)]
    [InlineData(null)]
    public void A_place_in_an_earlier_hooks_code_counts_the_rows(IndexBase? current)
    {
        Assert.Equal(At(2, IndexBase.Modified), HookPositions.FromRow(Woven, 2, current));
        Assert.Equal(At(4, IndexBase.Modified), HookPositions.FromRow(Woven, 4, current));
    }

    [Fact]
    public void A_pick_in_the_original_is_translated()
    {
        Assert.Equal(At(2, IndexBase.Original), HookPositions.FromOriginal(Woven, 2, IndexBase.Original, true));
        Assert.Equal(At(5, IndexBase.Modified), HookPositions.FromOriginal(Woven, 2, IndexBase.Modified, true));
        Assert.Equal(At(5, IndexBase.Modified), HookPositions.FromOriginal(Woven, 2, null, true));
    }

    [Theory]
    [InlineData(IndexBase.Modified)]
    [InlineData(IndexBase.Original)]
    [InlineData(null)]
    public void A_pick_of_a_removed_instruction_is_refused(IndexBase? current) =>
        Assert.Equal((null, _removed), HookPositions.FromOriginal(Woven, 4, current, true));

    [Fact]
    public void A_new_hook_counts_the_game_method_until_an_earlier_hook_changes_it()
    {
        Assert.Equal(At(5, IndexBase.Modified), HookPositions.FromRow(Woven, 5, null));
        Assert.Equal(At(2, IndexBase.Original), HookPositions.FromRow(Untouched, 2, null));
        Assert.Equal(At(2, IndexBase.Original), HookPositions.FromOriginal(Untouched, 2, null, false));
    }

    [Theory]
    [InlineData(IndexBase.Original, IndexBase.Original)]
    [InlineData(IndexBase.Modified, IndexBase.Modified)]
    [InlineData(null, IndexBase.Original)]
    public void Without_a_preview_and_with_no_earlier_change_the_number_is_stored_as_it_is(IndexBase? current, IndexBase stored)
    {
        Assert.Equal(At(2, stored), HookPositions.FromOriginal(null, 2, current, false));
        Assert.Equal(At(2, stored), HookPositions.FromOriginal(Incomplete, 2, current, false));
    }

    [Theory]
    [InlineData(IndexBase.Modified)]
    [InlineData(null)]
    public void Without_a_preview_a_hook_behind_a_change_cannot_be_counted_after_it(IndexBase? current)
    {
        Assert.Equal((null, _notApplied), HookPositions.FromOriginal(null, 2, current, true));
        Assert.Equal((null, _notApplied), HookPositions.FromOriginal(Incomplete, 2, current, true));
    }

    [Fact]
    public void Without_a_preview_a_hook_that_counts_the_game_method_can_be_picked()
    {
        Assert.Equal(At(2, IndexBase.Original), HookPositions.FromOriginal(null, 2, IndexBase.Original, true));
        Assert.Equal(At(2, IndexBase.Original), HookPositions.FromOriginal(Incomplete, 2, IndexBase.Original, true));
    }

    [Fact]
    public void A_row_of_an_incomplete_preview_is_only_a_number_of_the_game_method()
    {
        Assert.Equal(At(2, IndexBase.Original), HookPositions.FromRow(Incomplete, 5, IndexBase.Original));
        Assert.Equal((null, _notApplied), HookPositions.FromRow(Incomplete, 5, IndexBase.Modified));
        Assert.Equal((null, _notApplied), HookPositions.FromRow(Incomplete, 5, null));
        Assert.Equal((null, _notApplied), HookPositions.FromRow(Incomplete, 2, IndexBase.Original)); // a row an earlier hook inserted
    }

    [Fact]
    public void An_incomplete_preview_does_not_say_where_a_number_that_counts_the_earlier_hooks_is()
    {
        Assert.Equal((null, "The earlier hooks cannot be applied, so it is not known which instruction this number means."), HookPositions.RowOf(Incomplete, 5, IndexBase.Modified));
        Assert.Equal((5, null), HookPositions.RowOf(Incomplete, 2, IndexBase.Original));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(40)]
    public void A_pick_outside_the_method_stores_nothing_also_without_a_complete_preview(int picked)
    {
        var reason = FormattableString.Invariant($"The method has no instruction #{picked}.");

        Assert.Equal((null, reason), HookPositions.FromOriginal(Incomplete, picked, IndexBase.Original, true));
        Assert.Equal((null, reason), HookPositions.FromRow(Incomplete, picked, IndexBase.Original));
        if (picked < 0)
        {
            Assert.Equal((null, reason), HookPositions.FromOriginal(null, picked, IndexBase.Original, false));
        }
    }

    [Theory]
    [InlineData(IndexBase.Modified)]
    [InlineData(IndexBase.Original)]
    [InlineData(null)]
    public void RowOf_finds_every_picked_row_again(IndexBase? current)
    {
        foreach (var preview in new[] { Woven, Untouched })
        {
            for (var row = 0; row < preview.Rows.Length; row++)
            {
                var place = Assert.NotNull(HookPositions.FromRow(preview, row, current).Place);

                Assert.Equal((row, null), HookPositions.RowOf(preview, place.Index, place.Base));
            }
        }
    }

    [Fact]
    public void RowOf_says_that_a_removed_instruction_is_removed() =>
        Assert.Equal((null, _removed), HookPositions.RowOf(Woven, 4, IndexBase.Original));

    [Theory]
    [InlineData(40, IndexBase.Modified)]
    [InlineData(40, IndexBase.Original)]
    [InlineData(8, IndexBase.Modified)]
    [InlineData(6, IndexBase.Original)]
    [InlineData(-1, IndexBase.Modified)]
    [InlineData(-1, IndexBase.Original)]
    public void A_number_outside_the_method_is_said(int index, IndexBase indexBase)
    {
        var reason = FormattableString.Invariant($"The method has no instruction #{index}.");

        Assert.Equal((null, reason), HookPositions.RowOf(Woven, index, indexBase));
    }

    [Theory]
    [InlineData(40)]
    [InlineData(-1)]
    public void A_pick_outside_the_method_stores_nothing(int picked)
    {
        var reason = FormattableString.Invariant($"The method has no instruction #{picked}.");

        Assert.Equal((null, reason), HookPositions.FromRow(Woven, picked, null));
        Assert.Equal((null, reason), HookPositions.FromOriginal(Woven, picked, IndexBase.Original, true));
    }
}
