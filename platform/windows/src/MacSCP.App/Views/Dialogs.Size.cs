using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace MacSCP.App.Views;

public sealed partial class Dialogs
{
    /// <summary>The line with the size of folders. Counting can take long, so it starts when asked for and ends with the window.</summary>
    private static void Count(Box box, Grid table, Func<Action<string>, CancellationToken, Task> measure)
    {
        var line = new StackPanel();
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 360, Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 3, 0, 3) };
        AutomationProperties.SetAutomationId(text, "FolderSize"); AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        var start = new Button { Content = "Count what is inside", HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(start, "Count");
        line.Children.Add(start); line.Children.Add(text);
        box.Line(table, "Size", line);
        var stop = new CancellationTokenSource();
        box.Closed += (_, _) => stop.Cancel();
        start.Click += async (_, _) =>
        {
            (start.Visibility, text.Visibility, text.Text) = (Visibility.Collapsed, Visibility.Visible, "Counting...");
            await measure(t => text.Text = t, stop.Token);
            text.Announce();
        };
    }
}
