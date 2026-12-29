using System.Windows;
using Oxide.Patcher.Desktop.ViewModels;

namespace Oxide.Patcher.Desktop.Views.Dialogs;

/// <summary>
/// A small modal window with a message and buttons, and a list of details when there is one, bound to a <see cref="MessageDialogViewModel"/>.
/// </summary>
internal sealed partial class MessageDialog
{
    /// <summary>
    /// Creates the dialog.
    /// </summary>
    /// <param name="viewModel">What to show; the dialog closes when it asks to.</param>
    /// <exception cref="ArgumentNullException"><paramref name="viewModel"/> is null.</exception>
    public MessageDialog(MessageDialogViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        InitializeComponent();
        DataContext = viewModel;
        if (viewModel.Details.Length > 0)
        {
            // Sentences with type and method names need more room than a question does.
            Width = 600;
            DetailsBox.Visibility = Visibility.Visible;
        }

        viewModel.CloseRequested += (_, _) => Close();
    }
}
