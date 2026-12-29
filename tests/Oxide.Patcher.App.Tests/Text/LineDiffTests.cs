using Oxide.Patcher.App.Models.Code;
using Xunit;

namespace Oxide.Patcher.App.Text;

public sealed class LineDiffTests
{
    [Fact]
    public void Equal_inputs_give_only_same_lines()
    {
        var lines = LineDiff.Compare(["a", "b", "a"], ["a", "b", "a"]);

        Assert.Equal([new DiffLine(DiffKind.Same, "a", 1), new DiffLine(DiffKind.Same, "b", 2), new DiffLine(DiffKind.Same, "a", 3)], lines);
        Assert.Empty(LineDiff.Compare([], []));
    }

    [Fact]
    public void An_added_line_is_marked_and_numbered()
    {
        var lines = LineDiff.Compare(["a", "c"], ["a", "b", "c", "d"]);

        Assert.Equal(
            [new DiffLine(DiffKind.Same, "a", 1), new DiffLine(DiffKind.Added, "b", 2), new DiffLine(DiffKind.Same, "c", 3), new DiffLine(DiffKind.Added, "d", 4)],
            lines);
    }

    [Fact]
    public void A_line_is_not_counted_at_both_the_start_and_the_end()
    {
        Assert.Equal([new DiffLine(DiffKind.Same, "a", 1), new DiffLine(DiffKind.Removed, "a", null)], LineDiff.Compare(["a", "a"], ["a"]));
        Assert.Equal([new DiffLine(DiffKind.Same, "a", 1), new DiffLine(DiffKind.Added, "a", 2)], LineDiff.Compare(["a"], ["a", "a"]));
        Assert.Equal(
            [new DiffLine(DiffKind.Same, "a", 1), new DiffLine(DiffKind.Added, "b", 2), new DiffLine(DiffKind.Same, "a", 3)],
            LineDiff.Compare(["a", "a"], ["a", "b", "a"]));
    }

    [Fact]
    public void A_changed_line_is_removed_then_added()
    {
        var lines = LineDiff.Compare(["a", "x", "y", "b", "z"], ["a", "p", "q", "b"]);

        Assert.Equal(
            [
                new DiffLine(DiffKind.Same, "a", 1),
                new DiffLine(DiffKind.Removed, "x", null),
                new DiffLine(DiffKind.Removed, "y", null),
                new DiffLine(DiffKind.Added, "p", 2),
                new DiffLine(DiffKind.Added, "q", 3),
                new DiffLine(DiffKind.Same, "b", 4),
                new DiffLine(DiffKind.Removed, "z", null),
            ],
            lines);
    }
}
