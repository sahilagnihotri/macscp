using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MacSCP.App.Models;
using MacSCP.App.Views;
using MacSCP.Core.Sites;
using MacSCP.Core.Tests;

namespace MacSCP.App.Tests;

/// <summary>The real window and the real dialogs with the disposable server.</summary>
public sealed class ServerWindowTests(TestServer server) : IClassFixture<TestServer>
{
    private string New(string name) => Directory.CreateDirectory(Path.Combine(server.Local, name)).FullName;

    private Site Site(string files) => new() { Name = "Test", Host = TestServer.Host, Port = TestServer.Port, Username = TestServer.User, Auth = SiteAuth.Password, LocalDirectory = files, RemoteDirectory = server.Remote };

    private static async Task<Window> DialogAsync(string title)
    {
        Window? found = null;
        await Ui.UntilAsync(() => (found = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsLoaded && w is not MainWindow && (WindowTests.All<TextBlock>(w).Any(t => t.Text.Contains(title)) || WindowTests.All<TextBox>(w).Any(t => t.Text.Contains(title))))) is not null, title);
        return found!;
    }

    /// <summary>Waits for something that a dialog may hold up, and says which one did.</summary>
    private static async Task<bool> EndAsync(Task<bool> task)
    {
        if (await Task.WhenAny(task, Task.Delay(15_000)) == task) return await task;
        var open = Application.Current.Windows.OfType<Window>().Where(w => w is not MainWindow).ToList();
        var said = string.Join(" / ", open.SelectMany(w => WindowTests.All<TextBlock>(w)).Select(t => t.Text));
        open.ForEach(w => w.Close());
        throw new TimeoutException("Held up by: " + said);
    }

    private static void Click(Window w, string id) => WindowTests.All<Button>(w).Single(b => AutomationProperties.GetAutomationId(b) == id).RaiseEvent(new(ButtonBase.ClickEvent));

    [Fact]
    public Task Asks_for_a_missing_password_and_takes_files_that_are_dropped() => WindowTests.WithAsync(New("profile"), async (w, list, _) =>
    {
        var files = New("files"); var away = New("away");
        File.WriteAllText(Path.Combine(files, "a.txt"), "a"); File.WriteAllText(Path.Combine(away, "b.txt"), "b"); File.WriteAllText(Path.Combine(files, "behind.txt"), "c");
        TestServer.Shell($"mkdir {server.Remote}/into");
        var m = w.Current.Model;
        var connecting = w.Dispatcher.InvokeAsync(() => m.ConnectAsync(Site(files), null, false)).Task.Unwrap();   // Posted, because a dialog holds up its caller.
        var ask = await DialogAsync("Password for tester@127.0.0.1");
        var box = WindowTests.All<PasswordBox>(ask).Single();
        Assert.True(box.IsKeyboardFocused);
        box.Password = "wrong";
        Click(ask, "AnswerLogin");
        Click(await DialogAsync("SHA256:"), "AnswerTrustonce");
        await Ui.UntilAsync(() => !ask.IsLoaded, "the first question to close");
        ask = await DialogAsync("Password for tester@127.0.0.1");
        WindowTests.All<PasswordBox>(ask).Single().Password = TestServer.Password;
        Click(ask, "AnswerLogin");
        Assert.True(await EndAsync(connecting));

        // From the pane beside it, onto a folder.
        var there = (ListView)w.Current.RemoteView.FindName("List");
        await Ui.UntilAsync(() => m.Remote.Rows.Count > 1 && there.ItemContainerGenerator.ContainerFromIndex(1) is not null && m.Local.Rows.Any(r => r.Name == "a.txt"), "both folders");
        list.SelectedItem = m.Local.Rows.Single(r => r.Name == "a.txt");
        var folder = (ListViewItem)there.ItemContainerGenerator.ContainerFromItem(m.Remote.Rows.Single(r => r.Name == "into"));
        var beside = new DataObject("MacSCP.Pane", m.Local);
        Assert.Equal(DragDropEffects.Copy, Drag(folder, DragDrop.DragOverEvent, beside));
        Assert.True(PaneView.GetIsDropTarget(folder));
        Drag(folder, DragDrop.DropEvent, beside);
        Assert.False(PaneView.GetIsDropTarget(folder));
        // From Explorer, onto the empty part of the list. The PC side takes nothing from there.
        var explorer = new DataObject(DataFormats.FileDrop, new[] { Path.Combine(away, "b.txt") });
        Assert.Equal(DragDropEffects.None, Drag(list, DragDrop.DragOverEvent, explorer));
        Drag(there, DragDrop.DragOverEvent, explorer);
        Drag(there, DragDrop.DropEvent, explorer);
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 2 && m.Transfers.Rows.All(r => r.Job.State == Core.Transfers.TransferState.Done), "both uploads");
        Assert.Equal("a b", TestServer.Shell($"cd {server.Remote} && echo $(cat into/a.txt) $(cat b.txt)"));

        // A pane is no target for itself, and the PC side of another window counts as files.
        Assert.Equal(DragDropEffects.None, Drag(there, DragDrop.DragOverEvent, new DataObject("MacSCP.Pane", m.Remote)));
        var other = new DataObject("MacSCP.Pane", new PaneModel(Side.Local));
        Assert.Equal(DragDropEffects.None, Drag(there, DragDrop.DragOverEvent, other));
        other.SetData(DataFormats.FileDrop, new[] { Path.Combine(away, "b.txt") });
        Assert.Equal(DragDropEffects.Copy, Drag(there, DragDrop.DragOverEvent, other));

        // A second server gets a second tab, and the first one stays connected.
        Assert.Equal(Visibility.Collapsed, w.Tabs.Visibility);
        var pressing = w.Dispatcher.InvokeAsync(() => w.Current.Press(Key.N, ModifierKeys.Control));
        LoginWindow? login = null;
        await Ui.UntilAsync(() => (login = Application.Current.Windows.OfType<LoginWindow>().SingleOrDefault(l => l.IsLoaded)) is not null, "the login window");
        var model = (LoginModel)login!.DataContext;
        (model.Host, model.Port, model.Username, model.RemoteDirectory) = (TestServer.Host, TestServer.Port.ToString(), TestServer.User, server.Remote);
        WindowTests.All<PasswordBox>(login).Single().Password = TestServer.Password;
        Click(login, "Login");
        Assert.True(await EndAsync(pressing.Task));
        var first = w.Sessions[0];
        var second = w.Sessions[1];   // The key was trusted once, so nobody asks again.
        await Ui.UntilAsync(() => second.Model.Remote.Rows.Any(r => r.Name == "into"), "the second session");
        Assert.True(m.IsConnected);
        Assert.Equal((second, Visibility.Visible, Visibility.Collapsed, Visibility.Visible), (w.Current, second.Visibility, first.Visibility, w.Tabs.Visibility));
        Assert.Equal(files, second.Model.Local.Path);

        // The one in the background goes on, and its question brings it to the front.
        Assert.True(m.Transfer(m.Local, [m.Local.Rows.Single(r => r.Name == "behind.txt")]));
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 3 && m.Transfers.Rows[2].Job.State == Core.Transfers.TransferState.Done, "the upload in the background");
        Assert.Equal(second, w.Current);
        m.Transfer(m.Local, [m.Local.Rows.Single(r => r.Name == "behind.txt")]);
        var conflict = await DialogAsync("is already there");
        Assert.Equal(first, w.Current);
        // Closing a tab with work left asks first.
        conflict.Close();
        await Ui.UntilAsync(() => !m.Transfers.IsUnfinished, "the end of the question");

        w.Current.Press(Key.Tab, ModifierKeys.Control);
        Assert.Equal(second, w.Current);
        w.Current.Press(Key.Tab, ModifierKeys.Control);
        Assert.Equal(first, w.Current);
        w.Current.Press(Key.Tab, ModifierKeys.Control | ModifierKeys.Shift);
        Assert.Equal(second, w.Current);
        w.Current.Press(Key.W, ModifierKeys.Control);
        Assert.Equal([first], w.Sessions);
        Assert.Equal((first, Visibility.Visible, Visibility.Collapsed), (w.Current, first.Visibility, w.Tabs.Visibility));
        await Ui.UntilAsync(() => !second.Model.IsConnected, "the closed session to end");
        Assert.True(m.IsConnected);
        w.Current.Press(Key.W, ModifierKeys.Control);   // The last one stays, without a server.
        await Ui.UntilAsync(() => !m.IsConnected, "the last session to end");
        Assert.Equal([first], w.Sessions);
    });

    [Fact]
    public Task Commands_act_on_the_row_with_the_cursor_when_none_is_selected() => WindowTests.WithAsync(New("cursor"), async (w, list, pane) =>
    {
        var files = New("cursor-files");
        File.WriteAllText(Path.Combine(files, "a.txt"), "a"); File.WriteAllText(Path.Combine(files, "b.txt"), "b");
        var m = w.Current.Model;
        var connecting = w.Dispatcher.InvokeAsync(() => m.ConnectAsync(Site(files), TestServer.Password, false)).Task.Unwrap();
        Click(await DialogAsync("SHA256:"), "AnswerTrustonce");
        Assert.True(await EndAsync(connecting));
        list.SelectedItems.Clear();
        w.Current.LocalView.FocusList();
        Assert.Empty(w.Current.LocalView.Chosen);   // ".." is never meant.
        w.Current.Press(Key.F5, 0);
        w.Current.Press(Key.Insert, 0);   // Only moves on to a.txt.
        Assert.Empty(pane.Selected);
        Assert.Empty(w.Current.RemoteView.Chosen);

        async Task AskedAsync(Key key, string title)
        {
            var pressing = w.Dispatcher.InvokeAsync(() => w.Current.Press(key, 0));
            (await DialogAsync(title)).Close();   // The same as Cancel.
            Assert.True(await EndAsync(pressing.Task));
        }
        await AskedAsync(Key.F8, "Delete \"a.txt\"?");
        await AskedAsync(Key.F6, "Move \"a.txt\"?");
        await AskedAsync(Key.F9, "a.txt");
        Assert.Empty(m.Transfers.Rows);
        w.Current.Press(Key.F5, 0);
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 1 && m.Transfers.Rows[0].Job.State == Core.Transfers.TransferState.Done, "the copy");
        Assert.Equal("a.txt", m.Transfers.Rows[0].Name);

        // A selection counts more than the cursor.
        list.SelectedItem = pane.Rows.Single(r => r.Name == "b.txt");
        Assert.Equal(["b.txt"], w.Current.LocalView.Chosen.Select(r => r.Name));
    });

    /// <summary>Real mouse drags need the mouse of the PC, so the events are raised here. WPF keeps their constructor to itself.</summary>
    private static DragDropEffects Drag(UIElement target, RoutedEvent e, IDataObject data)
    {
        var args = (DragEventArgs)typeof(DragEventArgs).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
            .Invoke([data, DragDropKeyStates.LeftMouseButton, DragDropEffects.Copy, target, new Point(5, 5)]);
        args.RoutedEvent = e;
        target.RaiseEvent(args);
        return args.Effects;
    }
}
