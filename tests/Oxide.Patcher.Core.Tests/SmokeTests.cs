using Oxide.Patcher.Diagnostics;
using Xunit;

namespace Oxide.Patcher;

public class SmokeTests
{
    [Fact]
    public void Core_assembly_loads()
    {
        Assert.Equal("Oxide.Patcher.Core", typeof(Severity).Assembly.GetName().Name);
    }
}
