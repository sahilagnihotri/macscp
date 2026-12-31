using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;

namespace MacSCP.App.Views;

internal static class Announcer
{
    /// <summary>Has a screen reader say a text that has changed. LiveSetting alone does nothing: WPF leaves the event to the app.</summary>
    public static void Announce(this TextBlock text) => text.Dispatcher.InvokeAsync(() =>
    {
        if (text.IsVisible && text.Text.Length > 0) UIElementAutomationPeer.CreatePeerForElement(text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }, DispatcherPriority.Background);   // After the text is bound and laid out, because a hidden one cannot be read.
}
