using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MacSCP.App.Models;

namespace MacSCP.App.Views;

public sealed partial class Dialogs
{
    public bool Leftovers(LeftoversModel model)
    {
        if (!owner.IsVisible) return false;   // The app is closing.
        var box = new Box(owner, "MacSCP", "Copies from an earlier session", "These files of a server were being edited when MacSCP closed. Your copies may hold changes that the server does not have. "
            + (model.CanSend ? "\"Send\" puts a copy back where it came from. When the file there has changed since, you are asked first." : "What you keep can be sent after the login to its server."));
        var list = new ListBox { Margin = new(0, 14, 0, 0), MinWidth = 440, MaxHeight = 300 };
        AutomationProperties.SetAutomationId(list, "Leftovers"); AutomationProperties.SetName(list, "Copies");
        foreach (var row in model.Rows)
        {
            var text = new StackPanel { Margin = new(2, 3, 2, 3) };
            text.Children.Add(new TextBlock { Text = row.Name });
            foreach (var line in new[] { row.From, row.Changed })
            {
                var quiet = new TextBlock { Text = line, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 480, HorizontalAlignment = HorizontalAlignment.Left };
                quiet.SetResourceReference(TextBlock.ForegroundProperty, "Quiet");
                text.Children.Add(quiet);
            }
            var item = new ListBoxItem { Content = text, Tag = row, ToolTip = row.Folder };
            AutomationProperties.SetName(item, row.ToString());
            list.Items.Add(item);
        }
        list.SelectedIndex = 0;
        box.Body.Children.Add(list);
        box.Say("What you keep stays where it is" + (model.CanSend ? ", and MacSCP does not ask about it again." : "."));
        var ask = new Dialogs(box);
        LeftoverRow? Chosen() => (list.SelectedItem as ListBoxItem)?.Tag as LeftoverRow;
        void Drop()
        {
            int at = list.SelectedIndex;
            list.Items.RemoveAt(at);
            if (list.Items.Count == 0) { box.DialogResult = true; return; }
            list.SelectedIndex = Math.Min(at, list.Items.Count - 1);
            (list.SelectedItem as ListBoxItem)?.Focus();
        }
        var send = model.CanSend ? box.Answer("Send", () => { if (Chosen() is { } row) { model.Send(row); Drop(); } }) : null;
        var open = box.Answer("Open folder", () => { if (Chosen() is { } row) model.ShowFolder(row, ask); });
        var delete = box.Answer("Delete", () =>
        {
            if (Chosen() is not { } row) return;
            model.Delete(row, ask);
            if (!model.Rows.Contains(row)) Drop();
        });
        box.Answer("Keep", () => box.DialogResult = true, isDefault: true, isCancel: true);
        list.SelectionChanged += (_, _) =>
        {
            open.IsEnabled = delete.IsEnabled = list.SelectedItem is not null;
            if (send is not null) send.IsEnabled = open.IsEnabled;
        };
        box.Loaded += (_, _) => (list.SelectedItem as ListBoxItem)?.Focus();
        box.Ask();
        return true;
    }
}
