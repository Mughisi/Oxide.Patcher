using CommunityToolkit.Mvvm.ComponentModel;

namespace Oxide.Patcher.Desktop.Models;

/// <summary>
/// Choices about how things are shown that hold in every window for as long as the application runs; nothing is saved.
/// </summary>
internal sealed class ViewSettings : ObservableObject
{
    private bool _wrapCode = true;

    private ViewSettings()
    {
    }

    /// <summary>
    /// The one instance.
    /// </summary>
    public static ViewSettings Current { get; } = new();

    /// <summary>
    /// Whether long lines of the C# viewer wrap. True at the start.
    /// </summary>
    public bool WrapCode
    {
        get => _wrapCode;
        set => SetProperty(ref _wrapCode, value);
    }
}
