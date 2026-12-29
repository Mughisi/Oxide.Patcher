using System.Text;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Projects;
using Oxide.Patcher.Serialization.V2;
using Xunit;

namespace Oxide.Patcher.Serialization;

public sealed class OpjLayerStoreContractTests : LayerStoreContract
{
    protected override ILayerStore CreateStore() => new OpjLayerStore(System.IO.Path.Combine(Directory, "main.opj"));

    protected override ILayerStore CreateMissingStore() => new OpjLayerStore(System.IO.Path.Combine(Directory, "nope", "missing.opj"));
}

public sealed class OpjLayerStoreTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string PathOf(string name) => _temp.Combine(name);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// A file stream that dies half way through a write, like a full disk.
    /// </summary>
    private sealed class DyingFileStream(string path) : FileStream(path, FileMode.Create, FileAccess.Write)
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer[..(buffer.Length / 2)], cancellationToken);
            throw new IOException("disk full");
        }
    }

    [Fact]
    public async Task Save_writes_v2_with_a_trailing_newline_and_creates_missing_directories()
    {
        var path = PathOf(System.IO.Path.Combine("a", "b", "main.opj"));

        await new OpjLayerStore(path).SaveAsync(OpjSamples.Layer(), Token);

        var bytes = await File.ReadAllBytesAsync(path, Token);
        Assert.Equal(OpjV2Writer.Write(OpjSamples.Layer()), bytes);
        Assert.Equal(2, OpjSchema.Detect(bytes));
        Assert.False(File.Exists(path + ".bak"));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task Loading_says_whether_the_file_is_in_the_legacy_format()
    {
        var legacy = PathOf("legacy.opj");
        await File.WriteAllTextAsync(legacy, """{ "Name": "Old", "Manifests": [] }""", Token);
        var current = PathOf("current.opj");
        await new OpjLayerStore(current).SaveAsync(OpjSamples.Layer(), Token);

        Assert.True((await new OpjLayerStore(legacy).LoadAsync(Token)).IsLegacyFormat);
        Assert.False((await new OpjLayerStore(current).LoadAsync(Token)).IsLegacyFormat);
        Assert.False((await new OpjLayerStore(PathOf("missing.opj")).LoadAsync(Token)).IsLegacyFormat);
    }

    [Fact]
    public async Task Save_keeps_the_previous_content_as_a_bak_file()
    {
        var path = PathOf("main.opj");
        var store = new OpjLayerStore(path);
        await store.SaveAsync(OpjSamples.Layer(), Token);
        var first = await File.ReadAllBytesAsync(path, Token);

        await store.SaveAsync(OpjSamples.Layer("changed"), Token);

        Assert.Equal(OpjV2Writer.Write(OpjSamples.Layer("changed")), await File.ReadAllBytesAsync(path, Token));
        Assert.Equal(first, await File.ReadAllBytesAsync(path + ".bak", Token));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task A_save_that_changes_nothing_does_not_touch_the_file_or_its_backup()
    {
        var path = PathOf("main.opj");
        var store = new OpjLayerStore(path);
        await store.SaveAsync(OpjSamples.Layer(), Token);
        await store.SaveAsync(OpjSamples.Layer("second"), Token);
        var old = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, old);
        File.SetLastWriteTimeUtc(path + ".bak", old);
        var bak = await File.ReadAllBytesAsync(path + ".bak", Token);

        await store.SaveAsync(OpjSamples.Layer("second"), Token);

        Assert.Equal(old, File.GetLastWriteTimeUtc(path));
        Assert.Equal(old, File.GetLastWriteTimeUtc(path + ".bak"));
        Assert.Equal(bak, await File.ReadAllBytesAsync(path + ".bak", Token));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task A_no_op_save_does_not_create_a_backup_and_a_real_change_still_does()
    {
        var path = PathOf("main.opj");
        var store = new OpjLayerStore(path);
        await store.SaveAsync(OpjSamples.Layer(), Token);
        await store.SaveAsync(OpjSamples.Layer(), Token);
        Assert.False(File.Exists(path + ".bak"));
        var first = await File.ReadAllBytesAsync(path, Token);

        await store.SaveAsync(OpjSamples.Layer("changed"), Token);

        Assert.Equal(first, await File.ReadAllBytesAsync(path + ".bak", Token));
    }

    [Fact]
    public async Task A_v1_file_converted_to_v2_keeps_its_v1_copy_through_a_second_unchanged_save()
    {
        var path = PathOf("Rust.opj");
        var v1 = Encoding.UTF8.GetBytes(OpjSamples.V1Fixture);
        await File.WriteAllBytesAsync(path, v1, Token);
        var store = new OpjLayerStore(path);
        var layer = (await store.LoadAsync(Token)).Layer!;

        await store.SaveAsync(layer, Token);
        await store.SaveAsync((await store.LoadAsync(Token)).Layer!, Token);

        Assert.Equal(v1, await File.ReadAllBytesAsync(path + ".bak", Token));
    }

    [Fact]
    public async Task Save_is_atomic_a_failed_write_leaves_the_old_file_and_a_backup_exists()
    {
        var path = PathOf("main.opj");
        var healthy = new OpjLayerStore(path);
        await healthy.SaveAsync(OpjSamples.Layer(), Token);
        await healthy.SaveAsync(OpjSamples.Layer("current"), Token);
        var current = await File.ReadAllBytesAsync(path, Token);
        var backup = await File.ReadAllBytesAsync(path + ".bak", Token);

        var failing = new OpjLayerStore(path, static temp => new DyingFileStream(temp));
        await Assert.ThrowsAsync<IOException>(async () => await failing.SaveAsync(OpjSamples.Layer("never written"), Token));

        Assert.Equal(current, await File.ReadAllBytesAsync(path, Token));
        Assert.Equal(backup, await File.ReadAllBytesAsync(path + ".bak", Token));
        Assert.False(File.Exists(path + ".tmp"));
        var reloaded = await healthy.LoadAsync(Token);
        Assert.Equal(OpjSamples.Layer("current"), reloaded.Layer);
    }

    [Fact]
    public async Task A_failed_first_write_leaves_no_file_at_all()
    {
        var path = PathOf("main.opj");
        var failing = new OpjLayerStore(path, static temp => new DyingFileStream(temp));

        await Assert.ThrowsAsync<IOException>(async () => await failing.SaveAsync(OpjSamples.Layer(), Token));

        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task A_cancelled_save_changes_nothing()
    {
        var path = PathOf("main.opj");
        var store = new OpjLayerStore(path);
        await store.SaveAsync(OpjSamples.Layer(), Token);
        var before = await File.ReadAllBytesAsync(path, Token);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await store.SaveAsync(OpjSamples.Layer("x"), cts.Token));

        Assert.Equal(before, await File.ReadAllBytesAsync(path, Token));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task Every_save_uses_a_temp_name_of_its_own_so_concurrent_saves_cannot_delete_each_others()
    {
        var path = PathOf("main.opj");
        var temps = new List<string>();
        var store = new OpjLayerStore(path, temp =>
        {
            temps.Add(temp);

            return new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
        });

        await store.SaveAsync(OpjSamples.Layer(), Token);
        await store.SaveAsync(OpjSamples.Layer("changed"), Token);

        Assert.Equal(2, temps.Distinct(StringComparer.Ordinal).Count());
        Assert.All(temps, t => Assert.Matches(@"main\.opj\.[0-9a-f]{32}\.tmp$", t));
        Assert.All(temps, t => Assert.False(File.Exists(t)));
    }

    [Fact]
    public async Task A_stale_temp_file_from_a_crash_is_overwritten()
    {
        var path = PathOf("main.opj");
        await File.WriteAllTextAsync(path + ".tmp", "garbage from a crashed save", Token);

        await new OpjLayerStore(path).SaveAsync(OpjSamples.Layer(), Token);

        Assert.Equal(OpjV2Writer.Write(OpjSamples.Layer()), await File.ReadAllBytesAsync(path, Token));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task Load_reads_a_v1_file_and_names_the_layer_after_the_file()
    {
        var path = PathOf("Rust.opj");
        await File.WriteAllTextAsync(path, OpjSamples.V1Fixture, Token);

        var result = await new OpjLayerStore(path).LoadAsync(Token);

        Assert.Empty(result.Diagnostics);
        var layer = Assert.IsType<Layer>(result.Layer);
        Assert.Equal("Rust", layer.Name);
        Assert.Equal(LayerRole.Base, layer.Role);
        Assert.Equal(4, layer.Manifests.Single().Hooks.Length);
    }

    [Fact]
    public async Task Load_passes_on_the_diagnostics_of_a_v1_file()
    {
        var path = PathOf("Broken.opj");
        await File.WriteAllTextAsync(path, OpjSamples.V1Fixture.Replace("\"ReturnBehavior\": 1", "\"ReturnBehavior\": 99", StringComparison.Ordinal), Token);

        var result = await new OpjLayerStore(path).LoadAsync(Token);

        Assert.NotNull(result.Layer);
        Assert.Equal(3, result.Layer.Manifests.Single().Hooks.Length);
        Assert.Equal(DiagnosticCodes.InvalidEnumValue, result.Diagnostics[0].Code);
        Assert.Equal(DiagnosticCodes.MissingBaseHook, result.Diagnostics[1].Code); // the clone lost its base, which was the broken hook
        Assert.Equal(2, result.Diagnostics.Length);
    }

    [Fact]
    public async Task Saving_a_layer_loaded_from_v1_converts_the_file_to_v2_and_keeps_the_v1_as_bak()
    {
        var path = PathOf("Rust.opj");
        var v1 = Encoding.UTF8.GetBytes(OpjSamples.V1Fixture);
        await File.WriteAllBytesAsync(path, v1, Token);
        var store = new OpjLayerStore(path);
        var loaded = (await store.LoadAsync(Token)).Layer!;

        await store.SaveAsync(loaded, Token);

        Assert.Equal(2, OpjSchema.Detect(await File.ReadAllBytesAsync(path, Token)));
        Assert.Equal(v1, await File.ReadAllBytesAsync(path + ".bak", Token));
        var reloaded = (await store.LoadAsync(Token)).Layer!;
        Assert.Equal(
            loaded.Manifests.Single().Hooks.OrderBy(static h => h.Id.Value, StringComparer.Ordinal),
            reloaded.Manifests.Single().Hooks.OrderBy(static h => h.Id.Value, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{ not json")]
    [InlineData("[1, 2]")]
    [InlineData("{\"schema\": 2, \"layer\": 5}")]
    public async Task Load_of_a_damaged_file_returns_diagnostics_not_an_exception(string content)
    {
        var path = PathOf("damaged.opj");
        await File.WriteAllTextAsync(path, content, Token);

        var result = await new OpjLayerStore(path).LoadAsync(Token);

        Assert.Null(result.Layer);
        Assert.Contains(result.Diagnostics, static d => d.Severity == Severity.Error);
    }

    [Fact]
    public async Task Load_of_a_path_that_is_a_directory_returns_a_diagnostic()
    {
        var result = await new OpjLayerStore(_temp.Path).LoadAsync(Token);

        Assert.Null(result.Layer);
        Assert.Equal(DiagnosticCodes.FileUnreadable, Assert.Single(result.Diagnostics).Code);
    }

    [Fact]
    public async Task Load_of_a_missing_file_says_which_file()
    {
        var path = PathOf("missing.opj");

        var result = await new OpjLayerStore(path).LoadAsync(Token);

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.FileNotFound, diagnostic.Code);
        Assert.Contains("missing.opj", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Load_honours_cancellation()
    {
        var path = PathOf("main.opj");
        await new OpjLayerStore(path).SaveAsync(OpjSamples.Layer(), Token);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await new OpjLayerStore(path).LoadAsync(cts.Token));
    }
}
