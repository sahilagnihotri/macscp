using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MacSCP.App.Views;
using MacSCP.Core.Tests;

namespace MacSCP.App.Tests;

public sealed partial class ServerWindowTests
{
    /// <summary>Presses a key that opens a dialog, and gives the dialog and the end of the command.</summary>
    private static async Task<(Window Dialog, Task<bool> End)> OpenAsync(MainWindow w, Key key, ModifierKeys modifiers, string title)
    {
        var pressing = w.Dispatcher.InvokeAsync(() => w.Current.Press(key, modifiers));
        return (await DialogAsync(title), pressing.Task);
    }

    private static T Part<T>(DependencyObject of, string id) where T : FrameworkElement => WindowTests.All<T>(of).Single(c => AutomationProperties.GetAutomationId(c) == id);

    [Fact]
    public Task Keys_make_a_file_select_by_name_and_move() => WindowTests.WithAsync(New("commands"), async (w, _, _) =>
    {
        TestServer.Shell($"cd {server.Remote} && mkdir -p goal && touch one.log two.log three.txt");
        await ConnectAsync(w, New("commands-files"));
        var remote = w.Current.Model.Remote;
        await remote.RefreshAsync();
        w.Current.RemoteView.FocusList();

        async Task TypeAsync(Key key, ModifierKeys modifiers, string title, string text, string answer)
        {
            var (dialog, end) = await OpenAsync(w, key, modifiers, title);
            WindowTests.All<TextBox>(dialog).Single().Text = text;
            Click(dialog, answer);
            Assert.True(await EndAsync(end));
        }
        await TypeAsync(Key.F7, ModifierKeys.Shift, "New file", "made.txt", "AnswerCreate");
        await Ui.UntilAsync(() => remote.Rows.Any(r => r.Name == "made.txt"), "the new file");

        w.Current.RemoteView.List.SelectedItems.Clear();
        await TypeAsync(Key.Add, 0, "Select by name", "*.log; *.txt", "AnswerSelect");
        await TypeAsync(Key.OemMinus, ModifierKeys.Control, "Deselect by name", "*.txt", "AnswerDeselect");
        Assert.Equal(["one.log", "two.log"], w.Current.RemoteView.Chosen.Select(r => r.Name).Order());

        await TypeAsync(Key.F6, ModifierKeys.Shift, "Move 2 items", "goal", "AnswerMove");
        await Ui.UntilAsync(() => remote.Rows.All(r => r.Name != "one.log"), "the move");
        Assert.Equal("one.log two.log", TestServer.Shell($"cd {server.Remote}/goal && echo *"));
    });

    [Fact]
    public Task Properties_count_and_change_what_is_inside() => WindowTests.WithAsync(New("inside"), async (w, _, _) =>
    {
        TestServer.Shell($"cd {server.Remote} && mkdir -p tree/sub && printf 12345 > tree/sub/f && chmod 600 tree/sub/f && chmod 700 tree tree/sub");
        await ConnectAsync(w, New("inside-files"));
        var remote = w.Current.Model.Remote;
        await remote.RefreshAsync();
        w.Current.RemoteView.FocusList();
        w.Current.RemoteView.List.SelectedItem = remote.Rows.Single(r => r.Name == "tree");
        var (dialog, end) = await OpenAsync(w, Key.F9, 0, "tree");
        Press(dialog, "Count");
        await Ui.UntilAsync(() => Part<TextBlock>(dialog, "FolderSize").Text == "5 B in 1 file and 1 folder", "the size");
        var change = Part<Button>(dialog, "AnswerChangerights");
        var inside = Part<CheckBox>(dialog, "Inside");
        Assert.False(change.IsEnabled);   // Nothing to do yet.
        inside.IsChecked = true;
        inside.RaiseEvent(new(ButtonBase.ClickEvent));
        Assert.True(change.IsEnabled);   // The same rights, but now for what is inside too.
        Part<TextBox>(dialog, "Octal").Text = "640";
        Click(dialog, "AnswerChangerights");
        Assert.True(await EndAsync(end));
        await Ui.UntilAsync(() => TestServer.Shell($"cd {server.Remote} && echo $(stat -c %a tree tree/sub tree/sub/f)") == "750 750 640", "the rights");
    });

    [Fact]
    public Task Bookmarks_lead_back_to_a_folder() => WindowTests.WithAsync(New("bookmarks"), async (w, _, _) =>
    {
        TestServer.Shell($"mkdir -p {server.Remote}/my_place");
        await ConnectAsync(w, New("bookmarks-files"));
        var (view, remote) = (w.Current.RemoteView, w.Current.Model.Remote);
        view.FocusList();
        Assert.True(await remote.GoAsync(server.Remote + "/my_place"));
        ContextMenu Open()
        {
            w.Current.Press(Key.B, ModifierKeys.Control);
            return view.BookmarksButton.ContextMenu!;
        }
        static void Choose(ContextMenu menu, MenuItem item) { item.RaiseEvent(new(MenuItem.ClickEvent)); menu.IsOpen = false; }
        var menu = Open();
        var only = Assert.IsType<MenuItem>(Assert.Single(menu.Items));
        Assert.Equal("Remember this folder", only.Header);
        Choose(menu, only);
        Assert.True(await remote.GoAsync(server.Remote));
        menu = Open();
        var place = Assert.Single(menu.Items.OfType<MenuItem>(), i => AutomationProperties.GetName(i) == server.Remote + "/my_place");
        Choose(menu, place);
        await Ui.UntilAsync(() => remote.Path == server.Remote + "/my_place", "the bookmark");
        menu = Open();
        Assert.Equal("Forget this folder", ((MenuItem)menu.Items[0]!).Header);
        Choose(menu, (MenuItem)menu.Items[0]!);
        Assert.Empty(w.Current.Model.BookmarksOf(remote));
    });
}
