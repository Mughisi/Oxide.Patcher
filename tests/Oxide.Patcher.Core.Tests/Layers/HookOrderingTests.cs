using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization;
using Xunit;

namespace Oxide.Patcher.Layers;

public class HookOrderingTests
{
    [Fact]
    public void A_csharp_hook_is_positioned_by_its_index_in_the_modified_body()
    {
        var hook = OpjSamples.CSharp();

        Assert.True(HookOrdering.TryGetPosition(hook, out var index, out var indexBase));
        Assert.Equal(7, index);
        Assert.Equal(IndexBase.Modified, indexBase);
    }
}
