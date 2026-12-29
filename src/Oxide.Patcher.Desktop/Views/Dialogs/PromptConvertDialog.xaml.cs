using System.Windows;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Desktop.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Desktop.Views.Dialogs;

/// <summary>
/// The dialog that asks for the settings a Modify hook gets when it becomes a Simple hook. It edits the <see cref="ConvertDialogViewModel"/> it is given; the Convert button is enabled
/// while <see cref="ConvertDialogViewModel.CanAccept"/> is true, and the reason it is not is shown next to the buttons. Accepting sets the dialog result; the values are already in the view-model.
/// </summary>
internal sealed partial class PromptConvertDialog
{
    /// <summary>
    /// Creates the dialog.
    /// </summary>
    /// <param name="viewModel">The values to edit.</param>
    /// <exception cref="ArgumentNullException"><paramref name="viewModel"/> is null.</exception>
    public PromptConvertDialog(ConvertDialogViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        ReturnOptions =
        [
            new(ReturnBehavior.Continue, "Continue, ignore the value"),
            new(ReturnBehavior.ExitWhenValidType, "Return from the method when the value has the method's return type"),
            new(ReturnBehavior.ExitWhenNonNull, "Return from the method when the value is not null"),
            new(ReturnBehavior.UseArgumentString, "As the argument string says"),
        ];
        ArgumentOptions =
        [
            new(ArgumentBehavior.None, "No arguments"),
            new(ArgumentBehavior.JustThis, "Only this"),
            new(ArgumentBehavior.JustParams, "Only the method's parameters"),
            new(ArgumentBehavior.All, "this and the method's parameters"),
            new(ArgumentBehavior.UseArgumentString, "As the argument string says"),
        ];
        InitializeComponent();
        DataContext = viewModel;
    }

    /// <summary>
    /// What a Simple hook can do with the value a plugin returns. The retired <see cref="ReturnBehavior.ModifyRefArg"/> is not offered.
    /// </summary>
    public IReadOnlyList<EnumOption<ReturnBehavior>> ReturnOptions { get; }

    /// <summary>
    /// Which arguments a Simple hook can pass.
    /// </summary>
    public IReadOnlyList<EnumOption<ArgumentBehavior>> ArgumentOptions { get; }

    private void OnAcceptClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
