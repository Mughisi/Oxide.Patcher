using Xunit;

namespace Oxide.Patcher.Assemblies;

public sealed class AssemblyPathTests
{
    [Theory]
    [InlineData("C:\\x.dll")]
    [InlineData("C:/x.dll")]
    [InlineData("..\\x.dll")]
    [InlineData("../x.dll")]
    [InlineData("a/../../x")]
    [InlineData("a\\..\\..\\x")]
    [InlineData("a\0b.dll")]
    [InlineData("sub/a.dll:x")]
    [InlineData("a.dll::$DATA")]
    [InlineData("sub/C:/a.dll")]
    [InlineData("/x.dll")]
    [InlineData("\\\\server\\share\\x.dll")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("a/..")]
    public void A_path_that_is_rooted_escapes_or_names_a_stream_is_not_valid(string path)
    {
        Assert.False(AssemblyPath.TryNormalize(path, out var normalized));
        Assert.Equal(string.Empty, normalized);
        Assert.Throws<ArgumentException>(() => AssemblyPath.Normalize(path, "p"));
    }

    [Theory]
    [InlineData("CON.dll")]
    [InlineData("nul")]
    [InlineData("COM1")]
    [InlineData("sub/lpt9.dll")]
    [InlineData("aux/x.dll")]
    [InlineData("Prn .dll")]
    [InlineData("x.dll.")]
    [InlineData("x.dll ")]
    [InlineData("sub./x.dll")]
    [InlineData("sub /x.dll")]
    public void A_Windows_device_name_or_a_segment_ending_in_a_dot_or_space_is_not_valid(string path)
    {
        Assert.False(AssemblyPath.TryNormalize(path, out _));
    }

    [Theory]
    [InlineData("CONSOLE.dll")]
    [InlineData("COM10.dll")]
    [InlineData("sub/Null.dll")]
    [InlineData("a.b.dll")]
    public void Names_that_only_look_like_device_names_stay_valid(string path)
    {
        Assert.True(AssemblyPath.TryNormalize(path, out _));
    }

    [Fact]
    public void A_null_path_is_not_valid()
    {
        Assert.False(AssemblyPath.TryNormalize(null, out _));
    }

    [Fact]
    public void A_segment_longer_than_255_characters_is_not_valid_and_does_not_throw()
    {
        Assert.False(AssemblyPath.TryNormalize(new string('a', 256) + ".dll", out _));
        Assert.False(AssemblyPath.TryNormalize("sub/" + new string('a', 5000) + ".dll", out _));
        Assert.True(AssemblyPath.TryNormalize(new string('a', 251) + ".dll", out _));
    }

    [Theory]
    [InlineData("X.dll", "X.dll")]
    [InlineData("./X.dll", "X.dll")]
    [InlineData("sub\\X.dll", "sub/X.dll")]
    [InlineData("sub//X.dll", "sub/X.dll")]
    [InlineData("a/./b\\c.dll", "a/b/c.dll")]
    [InlineData("a/../b.dll", "b.dll")]
    [InlineData("sub/X.dll/", "sub/X.dll")]
    public void A_valid_path_is_written_in_its_canonical_form(string path, string expected)
    {
        Assert.True(AssemblyPath.TryNormalize(path, out var normalized));
        Assert.Equal(expected, normalized);
    }
}
