using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization;
using Oxide.Patcher.Verification.Review;
using Xunit;

namespace Oxide.Patcher.Verification;

public class HookAnchorsTests
{
    [Theory]
    [InlineData(CSharpHookMode.Insert, 4, 1)]
    [InlineData(CSharpHookMode.Replace, 4, 4)]
    [InlineData(CSharpHookMode.Replace, 0, 1)]
    [InlineData(CSharpHookMode.ReplaceBody, 0, 1)]
    public void Its_anchor_is_as_long_as_what_it_replaces(CSharpHookMode mode, int replaceCount, int length)
    {
        var hook = OpjSamples.CSharp() with { Mode = mode, ReplaceCount = replaceCount };

        Assert.True(HookAnchors.TryGet(hook, out var index, out var indexBase, out var anchorLength));
        Assert.Equal(7, index);
        Assert.Equal(IndexBase.Modified, indexBase);
        Assert.Equal(length, anchorLength);
    }

    [Theory]
    [InlineData(CSharpHookMode.Insert, 4, 10)]
    [InlineData(CSharpHookMode.Replace, 4, 7)]
    [InlineData(CSharpHookMode.Replace, 0, 10)]
    public void What_it_replaces_has_to_fit_in_the_body(CSharpHookMode mode, int replaceCount, int limit)
    {
        var hook = OpjSamples.CSharp() with { Mode = mode, ReplaceCount = replaceCount };

        Assert.Equal(limit, HookAnchors.IndexLimit(hook, 10));
    }

    [Fact]
    public void Moving_its_anchor_changes_only_its_index()
    {
        var hook = OpjSamples.CSharp();

        Assert.Equal(hook with { InjectionIndex = 3 }, HookAnchors.WithIndex(hook, 3));
    }
}
