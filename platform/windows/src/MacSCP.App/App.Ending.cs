using System.Windows;
using MacSCP.App.Models;
using MacSCP.App.Views;

namespace MacSCP.App;

/// <summary>
/// Windows asks a program to end when an installer replaces its files, when the user signs out, and before a restart. WPF then closes
/// all windows and does not wait for an answer, so a transfer would stop although the user says no. So refuse first, then ask.
/// The installer goes on only after the program has ended. On signing out, Windows itself lets the user choose to end it anyway.
/// </summary>
public partial class App
{
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (Windows.OfType<MainWindow>().FirstOrDefault() is not { } window || !MainModel.MustAsk(window.Sessions.Select(v => v.Model))) return;
        e.Cancel = true;
        // Later: Windows waits for this answer only a few seconds.
        Dispatcher.BeginInvoke(() =>
        {
            if (!window.IsVisible) return;   // The user has quit already, and the last part files are being closed.
            window.Activate();
            // An open question comes first. It may be this very one, from an installer that tries again.
            if (window.OwnedWindows.Cast<Window>().Any(w => w.IsVisible)) return;
            window.Close();
        });
    }
}
