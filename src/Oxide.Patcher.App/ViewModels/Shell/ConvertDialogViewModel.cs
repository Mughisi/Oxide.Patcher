using CommunityToolkit.Mvvm.ComponentModel;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.App.ViewModels.Shell;

/// <summary>
/// What the user is asked when a Modify hook is converted to a Simple hook: what the hook does with the value a plugin returns, which arguments it passes and
/// the argument string. The dialog (shown through <see cref="Oxide.Patcher.App.Services.Platform.IDialogService.PromptConvertAsync(ConvertDialogViewModel)"/>) edits the properties;
/// the user can only accept when <see cref="CanAccept"/> is true.
/// </summary>
/// <remarks>Not thread-safe: used from the UI thread.</remarks>
public sealed partial class ConvertDialogViewModel : ObservableObject
{
    /// <summary>
    /// Creates the dialog view-model with the defaults of a new Simple hook: continue, no arguments, no argument string.
    /// </summary>
    /// <param name="hookName">The name of the hook that is converted, for the dialog's title.</param>
    /// <exception cref="ArgumentNullException"><paramref name="hookName"/> is null.</exception>
    public ConvertDialogViewModel(string hookName)
    {
        ArgumentNullException.ThrowIfNull(hookName);

        HookName = hookName;
    }

    /// <summary>
    /// The name of the hook that is converted.
    /// </summary>
    public string HookName { get; }

    /// <summary>
    /// What the hook does with the value a plugin returns.
    /// </summary>
    [ObservableProperty]
    public partial ReturnBehavior ReturnBehavior { get; set; } = ReturnBehavior.Continue;

    /// <summary>
    /// Which arguments the hook passes.
    /// </summary>
    [ObservableProperty]
    public partial ArgumentBehavior ArgumentBehavior { get; set; } = ArgumentBehavior.None;

    /// <summary>
    /// The argument string; it is checked while it is typed. It is used with <see cref="ArgumentBehavior.UseArgumentString"/> and <see cref="ReturnBehavior.UseArgumentString"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArgumentStringError))]
    [NotifyPropertyChangedFor(nameof(CanAccept))]
    public partial string ArgumentString { get; set; } = string.Empty;

    /// <summary>
    /// What is wrong with <see cref="ArgumentString"/>, in one line (the parser's own message); null when it is fine or empty.
    /// </summary>
    public string? ArgumentStringError => ArgumentStringParser.Parse(ArgumentString).Errors.FirstOrDefault()?.Message;

    /// <summary>
    /// Whether the dialog can be accepted: the argument string parses.
    /// </summary>
    public bool CanAccept => ArgumentStringError is null;
}
