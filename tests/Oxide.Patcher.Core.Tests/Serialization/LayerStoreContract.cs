using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Serialization.Projects;
using Xunit;

namespace Oxide.Patcher.Serialization;

/// <summary>
/// Behaviour every <see cref="ILayerStore"/> implementation must have. Derive and implement the two factories.
/// </summary>
public abstract class LayerStoreContract : IDisposable
{
    private readonly TempDirectory _directory = new();

    /// <summary>
    /// A scratch directory the derived class can place its store in.
    /// </summary>
    protected string Directory => _directory.Path;

    /// <summary>
    /// Creates a store that has nothing saved yet.
    /// </summary>
    protected abstract ILayerStore CreateStore();

    /// <summary>
    /// Creates a store whose backing storage does not exist (and cannot be read).
    /// </summary>
    protected abstract ILayerStore CreateMissingStore();

    [Fact]
    public async Task Load_after_Save_returns_an_equal_layer()
    {
        var store = CreateStore();
        var layer = OpjSamples.Layer("two\nlines");

        await store.SaveAsync(layer, TestContext.Current.CancellationToken);
        var result = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Empty(result.Diagnostics);
        Assert.Equal(layer, result.Layer);
    }

    [Fact]
    public async Task Load_after_a_second_Save_returns_the_latest_layer()
    {
        var store = CreateStore();
        await store.SaveAsync(OpjSamples.Layer(), TestContext.Current.CancellationToken);
        var second = OpjSamples.Layer("changed");

        await store.SaveAsync(second, TestContext.Current.CancellationToken);
        var result = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(second, result.Layer);
    }

    [Fact]
    public async Task Load_of_a_missing_file_returns_a_diagnostic_not_an_exception()
    {
        var result = await CreateMissingStore().LoadAsync(TestContext.Current.CancellationToken);

        Assert.Null(result.Layer);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(Severity.Error, diagnostic.Severity);
        Assert.StartsWith("OXP", diagnostic.Code, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _directory.Dispose();
        }
    }
}
