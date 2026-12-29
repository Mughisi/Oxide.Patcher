using Oxide.Patcher.Desktop.Services;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The parts of the file picker that need no dialog: the filter string and the path a picker returns.
/// </summary>
public class FilePickerTests
{
    [Fact]
    public void The_filter_string_has_one_entry_per_file_type_with_its_patterns()
    {
        var filter = FileDialogHelpers.BuildFilter([new("Oxide Patcher projects", "*.opproj;*.opj"), new("All files", "*.*")]);

        Assert.Equal("Oxide Patcher projects (*.opproj;*.opj)|*.opproj;*.opj|All files (*.*)|*.*", filter);
    }

    [Fact]
    public void An_empty_filter_list_offers_all_files()
    {
        Assert.Equal("All files (*.*)|*.*", FileDialogHelpers.BuildFilter([]));
    }

    [Fact]
    public void A_filter_with_a_pipe_or_a_blank_pattern_is_made_safe()
    {
        // A pipe would split the entry in two: it is replaced; a blank pattern matches everything.
        Assert.Equal("A/B (*.x)|*.x|Other (*.*)|*.*", FileDialogHelpers.BuildFilter([new("A|B", "*.x"), new("Other", " ")]));
    }

    [Fact]
    public void The_extension_of_the_first_filter_is_the_default_extension()
    {
        Assert.Equal("opproj", FileDialogHelpers.DefaultExtension([new("Projects", "*.opproj;*.opj")]));
        Assert.Equal("opj", FileDialogHelpers.DefaultExtension([new("Legacy", "*.opj")]));
        Assert.Equal(string.Empty, FileDialogHelpers.DefaultExtension([new("All", "*.*")]));
        Assert.Equal(string.Empty, FileDialogHelpers.DefaultExtension([]));
    }

    [Fact]
    public void A_path_from_a_picker_is_made_a_full_path_and_nonsense_gives_null()
    {
        Assert.Null(FileDialogHelpers.NormalizePath(null));
        Assert.Null(FileDialogHelpers.NormalizePath(""));
        Assert.Null(FileDialogHelpers.NormalizePath("  "));
        Assert.Null(FileDialogHelpers.NormalizePath("bad\0name"));
        Assert.Equal(Path.GetFullPath("relative.opproj"), FileDialogHelpers.NormalizePath("relative.opproj"));
        Assert.Equal(@"C:\games\Rust.opproj", FileDialogHelpers.NormalizePath(@"C:\games\sub\..\Rust.opproj"));
        Assert.True(Path.IsPathFullyQualified(FileDialogHelpers.NormalizePath("x.opj")!));
    }
}
