using System.Runtime.InteropServices;
using System.Windows;
using Oxide.Patcher.App.Services.Platform;

namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// The clipboard of Windows. Another process can hold the clipboard open (a remote desktop or a clipboard manager, say), and the call then fails with a <see cref="COMException"/>: it is tried
/// <see cref="Attempts"/> times with a short wait, and a clipboard that is still held is reported as false, never as an exception. Call it on the UI thread.
/// </summary>
internal sealed class WpfClipboardService : IClipboardService
{
    /// <summary>
    /// How many times a copy is tried.
    /// </summary>
    internal const int Attempts = 3;

    private static readonly TimeSpan _retryDelay = TimeSpan.FromMilliseconds(50);

    private readonly Action<string> _setText;
    private readonly Action<TimeSpan> _wait;

    /// <summary>
    /// Creates the service over the real clipboard.
    /// </summary>
    public WpfClipboardService()
        : this(Clipboard.SetText, Thread.Sleep)
    {
    }

    /// <summary>
    /// Creates the service over another way of setting the text and of waiting, so that a test needs no clipboard.
    /// </summary>
    /// <param name="setText">Puts the text on the clipboard; throws a <see cref="COMException"/> while the clipboard is held.</param>
    /// <param name="wait">Waits between two tries.</param>
    internal WpfClipboardService(Action<string> setText, Action<TimeSpan> wait)
    {
        _setText = setText;
        _wait = wait;
    }

    /// <inheritdoc />
    public bool TrySetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _setText(text);

                return true;
            }
            catch (ExternalException)
            {
                // COMException is an ExternalException; the newer WPF clipboard can throw the base class.
                if (attempt >= Attempts)
                {
                    return false;
                }

                _wait(_retryDelay);
            }
        }
    }
}
