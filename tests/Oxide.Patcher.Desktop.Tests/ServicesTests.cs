using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Desktop.Models;
using Oxide.Patcher.Desktop.Services;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.ViewModels;
using Oxide.Patcher.Desktop.Views.Dialogs;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The WPF dialog service and the services the container has to provide.
/// </summary>
public class ServicesTests
{
    private static WpfDialogService Create() => new(new MainThread(Dispatcher.CurrentDispatcher), new NoActiveWindow());

    private static bool Await(ValueTask<bool> call) => call.AsTask().GetAwaiter().GetResult();

    [Fact]
    public void Dialog_service_shows_and_returns_the_chosen_result()
    {
        StaRunner.Run(() =>
        {
            var service = Create();

            // A yes/no question, answered by clicking the first button; the dialog says what it was asked.
            string? title = null;
            string? message = null;
            var labels = new List<string>();
            WindowHelpers.WhenShown<MessageDialog>(dialog =>
            {
                var viewModel = (MessageDialogViewModel)dialog.DataContext;
                (title, message) = (viewModel.Title, viewModel.Message);
                labels.AddRange(viewModel.Choices.Select(static choice => choice.Label));
                WindowHelpers.Click(WindowHelpers.ButtonLabelled(dialog, "Replace"));
            });
            Assert.True(Await(service.ConfirmAsync("Save project as", "Replace game.opproj?", "Replace", "Cancel")));
            Assert.Equal("Save project as", title);
            Assert.Equal("Replace game.opproj?", message);
            Assert.Equal(["Replace", "Cancel"], labels);
            Assert.Null(WindowHelpers.FindWindow<MessageDialog>());

            // The other button, chosen through the view-model's command.
            WindowHelpers.WhenShown<MessageDialog>(dialog =>
            {
                var viewModel = (MessageDialogViewModel)dialog.DataContext;
                viewModel.ChooseCommand.Execute(viewModel.Choices[1]);
            });
            Assert.False(Await(service.ConfirmAsync("Save project as", "Replace game.opproj?", "Replace", "Cancel")));

            // The question about unsaved changes: each of its three buttons gives its own answer.
            foreach (var (index, expected) in new[] { (0, SaveChoice.Save), (1, SaveChoice.Discard), (2, SaveChoice.Cancel) })
            {
                WindowHelpers.WhenShown<MessageDialog>(dialog =>
                {
                    var viewModel = (MessageDialogViewModel)dialog.DataContext;
                    Assert.Contains("Rust", viewModel.Message, StringComparison.Ordinal);
                    viewModel.ChooseCommand.Execute(viewModel.Choices[index]);
                });
                Assert.Equal(expected, service.AskToSaveAsync("Rust").AsTask().GetAwaiter().GetResult());
            }

            // An error dialog ends when the user presses OK.
            WindowHelpers.WhenShown<MessageDialog>(dialog => WindowHelpers.Click(WindowHelpers.ButtonLabelled(dialog, "OK")));
            service.ShowErrorAsync("Could not open", "The file is damaged.").AsTask().GetAwaiter().GetResult();
            Assert.Null(WindowHelpers.FindWindow<MessageDialog>());
        });
    }

    [Fact]
    public void The_details_dialog_scrolls_a_long_list_and_its_text_can_be_copied()
    {
        StaRunner.Run(() =>
        {
            var service = Create();
            var details = Enumerable.Range(1, 60).Select(static i => $"Hook 'Hook{i}' is not in the exported legacy file: its original index cannot be written after an earlier hook changes the method.").ToArray();
            var expected = string.Join(Environment.NewLine + Environment.NewLine, details);

            var texts = new List<string>();
            string? title = null;
            string? shown = null;
            string? automationName = null;
            string? selected = null;
            var readOnly = false;
            var canCopy = false;
            var scrollable = 0.0;
            var height = 0.0;
            var buttonBottom = 0.0;
            var contentHeight = 0.0;
            WindowHelpers.WhenShown<MessageDialog>(dialog =>
            {
                WindowHelpers.ApplyTheme(dialog);
                dialog.UpdateLayout();
                var box = (TextBox)dialog.FindName("DetailsBox");
                title = dialog.Title;
                texts.AddRange(WindowHelpers.VisibleTexts(dialog));
                (shown, readOnly, automationName) = (box.Text, box.IsReadOnly, AutomationProperties.GetName(box));
                scrollable = WindowHelpers.Descendants<ScrollViewer>(box).Single().ScrollableHeight;
                height = dialog.ActualHeight;

                // The OK button is under the list and inside the window.
                var ok = WindowHelpers.ButtonLabelled(dialog, "OK");
                var content = (FrameworkElement)dialog.Content;
                contentHeight = content.ActualHeight;
                buttonBottom = ok.TransformToAncestor(content).Transform(new Point(0, ok.ActualHeight)).Y;

                // Selecting and copying is what the text box offers; the clipboard of the machine is left alone.
                box.SelectAll();
                selected = box.SelectedText;
                canCopy = ApplicationCommands.Copy.CanExecute(null, box);
                WindowHelpers.Click(ok);
            });
            service.ShowDetailsAsync("Export as legacy .opj", "The file was written. 60 hooks were left out.", details).AsTask().GetAwaiter().GetResult();

            Assert.Equal("Export as legacy .opj", title);
            Assert.Contains("The file was written. 60 hooks were left out.", texts);
            Assert.Equal(expected, shown);
            Assert.True(readOnly);
            Assert.Equal("Details", automationName);
            Assert.True(scrollable > 0, "A long list scrolls.");
            Assert.InRange(height, 1, 600);
            Assert.InRange(buttonBottom, 1, contentHeight);
            Assert.Equal(expected, selected);
            Assert.True(canCopy);
            Assert.Null(WindowHelpers.FindWindow<MessageDialog>());

            // A dialog without details has no empty box under its message.
            var boxShown = true;
            WindowHelpers.WhenShown<MessageDialog>(dialog =>
            {
                boxShown = ((TextBox)dialog.FindName("DetailsBox")).IsVisible;
                WindowHelpers.Click(WindowHelpers.ButtonLabelled(dialog, "OK"));
            });
            service.ShowErrorAsync("Could not open", "The file is damaged.").AsTask().GetAwaiter().GetResult();
            Assert.False(boxShown);
        });
    }

    [Fact]
    public void A_question_with_details_lists_them_and_Enter_cancels()
    {
        StaRunner.Run(() =>
        {
            var service = Create();
            string[] details = ["Not in the exported legacy file: one.", "Not in the exported legacy file: two."];
            foreach (var (press, expected) in new[] { ("Export", true), ("Enter", false), ("Close", false) })
            {
                string? shown = null;
                var visible = false;
                var labels = new List<string>();
                var defaults = new List<object>();
                WindowHelpers.WhenShown<MessageDialog>(dialog =>
                {
                    var box = (TextBox)dialog.FindName("DetailsBox");
                    (shown, visible) = (box.Text, box.IsVisible);
                    labels.AddRange(((MessageDialogViewModel)dialog.DataContext).Choices.Select(static choice => choice.Label));
                    defaults.AddRange(WindowHelpers.Descendants<Button>(dialog).Where(static button => button.IsDefault).Select(static button => button.Content));
                    switch (press)
                    {
                        case "Export":
                            WindowHelpers.Click(WindowHelpers.ButtonLabelled(dialog, "Export"));
                            break;
                        case "Enter":
                            _ = AccessKeyManager.ProcessKey(PresentationSource.FromVisual(dialog), "\r", false);
                            break;
                        default:
                            dialog.Close();
                            break;
                    }
                });

                Assert.Equal(expected, Await(service.ConfirmDetailsAsync("Export as legacy .opj", "Export anyway?", details, "Export", "Cancel")));
                Assert.Equal(string.Join(Environment.NewLine + Environment.NewLine, details), shown);
                Assert.True(visible);
                Assert.Equal(["Export", "Cancel"], labels);
                Assert.Equal(["Cancel"], defaults);
            }
        });
    }

    [Fact]
    public void Enter_chooses_the_default_button_which_is_Cancel_when_the_question_says_so()
    {
        StaRunner.Run(() =>
        {
            var service = Create();
            foreach (var (choice, label) in new[] { (ConfirmDefault.Accept, "Patch anyway"), (ConfirmDefault.Cancel, "Cancel") })
            {
                var defaults = new List<object>();
                WindowHelpers.WhenShown<MessageDialog>(dialog =>
                {
                    defaults.AddRange(WindowHelpers.Descendants<Button>(dialog).Where(static button => button.IsDefault).Select(static button => button.Content));

                    // What the Enter key does in WPF: a default button is registered under the access key "\r" of its window.
                    _ = AccessKeyManager.ProcessKey(PresentationSource.FromVisual(dialog), "\r", false);
                });
                Assert.Equal(choice == ConfirmDefault.Accept, Await(service.ConfirmAsync("Title", "Sure?", "Patch anyway", "Cancel", choice)));
                Assert.Equal([label], defaults);
            }

            // Escape and the window's close button stay a no with either default.
            WindowHelpers.WhenShown<MessageDialog>(static dialog => dialog.Close());
            Assert.False(Await(service.ConfirmAsync("Title", "Sure?", "Patch anyway", "Cancel", ConfirmDefault.Cancel)));
        });
    }

    [Fact]
    public void Closing_a_dialog_without_choosing_gives_the_cancel_answer()
    {
        StaRunner.Run(() =>
        {
            var service = Create();

            WindowHelpers.WhenShown<MessageDialog>(static dialog => dialog.Close());
            Assert.False(Await(service.ConfirmAsync("Replace file", "Replace it?", "Replace", "Cancel")));

            WindowHelpers.WhenShown<MessageDialog>(static dialog => dialog.Close());
            Assert.Equal(SaveChoice.Cancel, service.AskToSaveAsync("Rust").AsTask().GetAwaiter().GetResult());
        });
    }

    [Fact]
    public void Dialogs_can_be_requested_from_another_thread_and_run_on_the_UI_thread()
    {
        StaRunner.RunAsync(async () =>
        {
            var service = Create();
            var uiThread = Environment.CurrentManagedThreadId;
            var dialogThread = 0;
            WindowHelpers.WhenShown<MessageDialog>(dialog =>
            {
                dialogThread = Environment.CurrentManagedThreadId;
                WindowHelpers.Click(WindowHelpers.ButtonLabelled(dialog, "Yes"));
            });

            // The call is made on a thread-pool thread: the service reaches the UI thread itself.
            var asked = Task.Run(() => service.ConfirmAsync("Question", "Sure?", "Yes", "No").AsTask());

            Assert.True(await asked);
            Assert.Equal(uiThread, dialogThread);
        });
    }

    [Fact]
    public void The_convert_dialog_edits_the_view_model_and_accepts_only_a_valid_argument_string()
    {
        StaRunner.Run(() =>
        {
            var service = Create();
            var viewModel = new ConvertDialogViewModel("OnPlayerHurt");
            var disabledWhileInvalid = false;
            string? errorShown = null;
            string? warning = null;
            WindowHelpers.WhenShown<PromptConvertDialog>(dialog =>
            {
                var convert = WindowHelpers.ButtonLabelled(dialog, "Convert");
                var errors = (TextBlock)dialog.FindName("ValidationErrors");
                warning = ((TextBlock)dialog.FindName("DiscardWarning")).Text;
                Assert.False(errors.IsVisible);

                // An argument string that does not parse: the error shows next to the buttons and Convert is disabled.
                viewModel.ArgumentString = "banana";
                dialog.UpdateLayout();
                disabledWhileInvalid = !convert.IsEnabled;
                errorShown = errors.IsVisible ? errors.Text : null;

                // A good one, and a different behaviour picked in the drop-down: Convert accepts.
                viewModel.ArgumentString = "this";
                viewModel.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
                dialog.UpdateLayout();
                Assert.True(convert.IsEnabled);
                Assert.False(errors.IsVisible);
                var returnBox = (ComboBox)dialog.FindName("ReturnBehaviorBox");
                returnBox.SelectedValue = ReturnBehavior.ExitWhenNonNull;
                WindowHelpers.Click(convert);
            });

            var accepted = Await(service.PromptConvertAsync(viewModel));

            Assert.True(accepted);
            Assert.True(disabledWhileInvalid);
            Assert.False(string.IsNullOrWhiteSpace(errorShown));
            Assert.Contains("discards the hook's instruction list", warning, StringComparison.Ordinal);
            Assert.Contains("Undo", warning, StringComparison.Ordinal);
            Assert.Equal(ReturnBehavior.ExitWhenNonNull, viewModel.ReturnBehavior);
            Assert.Equal(ArgumentBehavior.UseArgumentString, viewModel.ArgumentBehavior);
            Assert.Equal("this", viewModel.ArgumentString);
        });
    }

    [Fact]
    public void The_convert_button_has_the_accent_look_of_the_dark_theme_enabled_and_disabled()
    {
        StaRunner.Run(() =>
        {
            var viewModel = new ConvertDialogViewModel("OnPlayerHurt");
            var dialog = new PromptConvertDialog(viewModel);
            WindowHelpers.ApplyTheme(dialog);
            dialog.Show();
            try
            {
                dialog.UpdateLayout();
                var convert = WindowHelpers.ButtonLabelled(dialog, "Convert");

                // The theme's own button: the template of Style.Button.Accent (a Border named Root), not the light Aero2 default (a style without a template of its own falls back to that one: white text
                // on light blue when hovered, a light grey button when it is disabled).
                var root = Assert.IsType<Border>(convert.Template.FindName("Root", convert));
                Assert.DoesNotContain(WindowHelpers.Descendants<DependencyObject>(convert), static element => element.GetType().Name == "ButtonChrome");
                var accent = (SolidColorBrush)dialog.FindResource("Brush.Accent");
                Assert.Equal(accent.Color, Assert.IsType<SolidColorBrush>(root.Background).Color);
                Assert.True(convert.IsEnabled);
                Assert.Equal(1.0, root.Opacity);

                // Disabled (nothing can be accepted): the same button, dimmed; no grey Aero2 button on the dark dialog.
                viewModel.ArgumentString = "banana";
                dialog.UpdateLayout();
                Assert.False(convert.IsEnabled);
                Assert.True(root.Opacity < 1.0);
                Assert.Equal(accent.Color, Assert.IsType<SolidColorBrush>(root.Background).Color);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void The_convert_dialog_returns_false_when_cancelled()
    {
        StaRunner.Run(() =>
        {
            var service = Create();
            WindowHelpers.WhenShown<PromptConvertDialog>(static dialog => WindowHelpers.Click(WindowHelpers.ButtonLabelled(dialog, "Cancel")));

            Assert.False(Await(service.PromptConvertAsync(new ConvertDialogViewModel("OnPlayerHurt"))));
        });
    }

    [Fact]
    public void The_dialog_view_model_ignores_a_second_choice_and_a_button_it_does_not_have()
    {
        var yes = new DialogChoice("Yes", IsDefault: true);
        var no = new DialogChoice("No", IsCancel: true);
        var viewModel = new MessageDialogViewModel("Title", "Message", [yes, no]);
        var closed = 0;
        viewModel.CloseRequested += (_, _) => closed++;

        Assert.Same(no, viewModel.Result);
        viewModel.ChooseCommand.Execute(new DialogChoice("Other"));
        Assert.Null(viewModel.Chosen);
        viewModel.ChooseCommand.Execute(yes);
        viewModel.ChooseCommand.Execute(no);

        Assert.Same(yes, viewModel.Chosen);
        Assert.Same(yes, viewModel.Result);
        Assert.Equal(1, closed);
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageDialogViewModel("t", "m", []));
    }

    [Fact]
    public void The_dialog_picker_and_window_services_are_registered_and_resolvable()
    {
        StaRunner.Run(() =>
        {
            using var temp = new TempDirectory();
            using var host = App.BuildHost(TestApp.Paths(temp));

            Assert.IsType<WpfDialogService>(host.Services.GetRequiredService<IDialogService>());
            Assert.IsType<WpfFilePickerService>(host.Services.GetRequiredService<IFilePickerService>());
            Assert.IsType<WpfWindowService>(host.Services.GetRequiredService<IWindowService>());
            Assert.Same(host.Services.GetRequiredService<IDialogService>(), host.Services.GetRequiredService<IDialogService>());
            Assert.Same(host.Services.GetRequiredService<IAppPaths>(), host.Services.GetRequiredService<IAppPaths>());
            Assert.StartsWith(temp.Path, host.Services.GetRequiredService<IAppPaths>().SettingsDirectory, StringComparison.OrdinalIgnoreCase);
            Assert.IsAssignableFrom<IEditorViewModelFactory>(host.Services.GetRequiredService<IEditorViewModelFactory>());
            Assert.IsType<LauncherWindow>(host.Services.GetRequiredService<LauncherWindow>());
            Assert.IsType<UnhandledExceptionHandler>(host.Services.GetRequiredService<UnhandledExceptionHandler>());
        });
    }

    [Fact]
    public void The_editor_factory_of_the_container_builds_an_editor_view_model()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Factory project");

            using var editor = services.GetRequiredService<IEditorViewModelFactory>().Create(session);

            Assert.Same(session, editor.Session);
            Assert.Equal("Factory project", editor.Title);
            Assert.Equal(2, editor.HookCount);
        });
    }

    [Fact]
    public void Main_thread_runs_work_on_the_UI_thread_from_any_thread()
    {
        StaRunner.RunAsync(async () =>
        {
            var main = new MainThread(Dispatcher.CurrentDispatcher);
            var uiThread = Environment.CurrentManagedThreadId;

            Assert.True(main.IsOnMainThread);
            Assert.Equal(uiThread, main.Run(static () => Environment.CurrentManagedThreadId));
            Assert.Equal(uiThread, await main.RunAsync(static () => Environment.CurrentManagedThreadId));

            var elsewhere = await Task.Run(async () =>
            {
                var onPool = !main.IsOnMainThread;
                var asyncThread = await main.RunAsync(static () => Environment.CurrentManagedThreadId);

                return (onPool, asyncThread);
            });
            Assert.True(elsewhere.onPool);
            Assert.Equal(uiThread, elsewhere.asyncThread);

            // An exception of the work reaches the caller.
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await Task.Run(async () => await main.RunAsync(static () => throw new InvalidOperationException("boom")), TestContext.Current.CancellationToken));
        });
    }
}
