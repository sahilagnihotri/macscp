using System.Net;
using System.Net.Sockets;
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
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

/// <summary>The real window and the real dialogs with the disposable server.</summary>
public sealed partial class ServerWindowTests(TestServer server) : IClassFixture<TestServer>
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
    internal static async Task<bool> EndAsync(Task<bool> task)
    {
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(Ui.Patience))) == task) return await task;
        var open = Application.Current.Windows.OfType<Window>().Where(w => w is not MainWindow).ToList();
        var said = string.Join(" / ", open.SelectMany(w => WindowTests.All<TextBlock>(w)).Select(t => t.Text));
        open.ForEach(w => w.Close());
        throw new TimeoutException("Held up by: " + said);
    }

    /// <summary>An event that is raised does not close a dialog through its Cancel button, so that one closes the window, which is the same.</summary>
    private static void Click(Window w, string id) { if (id == "AnswerCancel") w.Close(); else Press(w, id); }

    private static void Press(Window w, string id) => WindowTests.All<Button>(w).Single(b => AutomationProperties.GetAutomationId(b) == id).RaiseEvent(new(ButtonBase.ClickEvent));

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
        // From Explorer, onto the empty part of the list. The PC side takes them too.
        var explorer = new DataObject(DataFormats.FileDrop, new[] { Path.Combine(away, "b.txt") });
        Assert.Equal(DragDropEffects.Copy, Drag(list, DragDrop.DragOverEvent, explorer));
        Drag(list, DragDrop.DropEvent, explorer);
        await Ui.UntilAsync(() => m.Local.Rows.Any(r => r.Name == "b.txt"), "the copy of Windows");
        Assert.Equal("b", File.ReadAllText(Path.Combine(files, "b.txt")));
        // What was taken from this very list stays where it is.
        var own = new DataObject("MacSCP.Pane", m.Local);
        own.SetData(DataFormats.FileDrop, new[] { Path.Combine(files, "b.txt") });
        Assert.Equal(DragDropEffects.None, Drag(list, DragDrop.DragOverEvent, own));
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
        Assert.True(await EndAsync(await LoginAsync(w, TestServer.Port)));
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

    private async Task ConnectAsync(MainWindow w, string files)
    {
        var connecting = w.Dispatcher.InvokeAsync(() => w.Current.Model.ConnectAsync(Site(files), TestServer.Password, false)).Task.Unwrap();
        Click(await DialogAsync("SHA256:"), "AnswerTrustonce");
        Assert.True(await EndAsync(connecting));
        await Ui.UntilAsync(() => w.Current.Model.Remote.IsInFolder && w.Current.Model.Local.Path == files, "both folders");
    }

    /// <summary>Fills in the login window that Ctrl+N opens.</summary>
    private async Task<Task<bool>> LoginAsync(MainWindow w, int port)
    {
        var pressing = w.Dispatcher.InvokeAsync(() => w.Current.Press(Key.N, ModifierKeys.Control));
        LoginWindow? login = null;
        await Ui.UntilAsync(() => (login = Application.Current.Windows.OfType<LoginWindow>().SingleOrDefault(l => l.IsLoaded)) is not null, "the login window");
        var model = (LoginModel)login!.DataContext;
        (model.Host, model.Port, model.Username, model.RemoteDirectory) = (TestServer.Host, port.ToString(), TestServer.User, server.Remote);
        WindowTests.All<PasswordBox>(login).Single().Password = TestServer.Password;
        Click(login, "Login");
        return pressing.Task;
    }

    [Fact]
    public Task Closing_a_tab_or_the_window_with_work_left_asks_first() => WindowTests.WithAsync(New("leaving"), async (w, _, _) =>
    {
        var files = New("leaving-files");
        using (var big = File.Create(Path.Combine(files, "big.bin"))) big.SetLength(300 << 20);
        await ConnectAsync(w, files);
        var first = w.Current;
        var m = first.Model;
        Assert.True(await EndAsync(await LoginAsync(w, TestServer.Port)));
        await Ui.UntilAsync(() => w.Sessions.Count == 2 && w.Current != first && w.Current.Model.Remote.IsInFolder, "the second tab");
        await Ui.UntilAsync(() => m.Local.Rows.Any(r => r.Name == "big.bin"), "the big file");
        Assert.True(m.Transfer(m.Local, [m.Local.Rows.Single(r => r.Name == "big.bin")]));
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 1, "the transfer");
        m.Transfers.Pause(m.Transfers.Rows);
        await Ui.UntilAsync(() => m.Transfers.Rows.Single().Job.State == Core.Transfers.TransferState.Paused, "the pause");

        async Task AskedAsync(Action close, string button)
        {
            var closing = w.Dispatcher.InvokeAsync(() => { close(); return true; });
            Click(await DialogAsync("Transfers are not finished"), button);
            Assert.True(await EndAsync(closing.Task));
        }
        // From the other tab: the question is about the whole window.
        await AskedAsync(w.Close, "AnswerCancel");
        Assert.True(w.IsVisible);
        Assert.Equal(2, w.Sessions.Count);
        w.Current.Press(Key.Tab, ModifierKeys.Control);
        Assert.Equal(first, w.Current);
        await AskedAsync(() => w.Current.Press(Key.W, ModifierKeys.Control), "AnswerCancel");
        Assert.Equal(2, w.Sessions.Count);
        Assert.True(m.IsConnected);
        await AskedAsync(() => w.Current.Press(Key.W, ModifierKeys.Control), "AnswerClosetab");
        await Ui.UntilAsync(() => !m.IsConnected, "the closed session to end");
        Assert.Single(w.Sessions);
        Assert.True(w.Current.Model.IsConnected);
    });

    private static List<Window> Dialogs() => [.. Application.Current.Windows.OfType<Window>().Where(x => x is not MainWindow && x.IsLoaded)];

    [Fact]
    public Task The_last_tab_stays_when_the_other_one_went_during_the_question() => WindowTests.WithAsync(New("last"), async (w, _, _) =>
    {
        var files = New("last-files");
        using (var big = File.Create(Path.Combine(files, "big.bin"))) big.SetLength(300 << 20);
        await ConnectAsync(w, files);
        var first = w.Current; var m = first.Model;
        await Ui.UntilAsync(() => m.Local.Rows.Any(r => r.Name == "big.bin"), "the big file");
        m.Transfer(m.Local, [m.Local.Rows.Single(r => r.Name == "big.bin")]);
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 1, "the transfer");
        m.Transfers.Pause(m.Transfers.Rows);
        await Ui.UntilAsync(() => m.Transfers.Rows[0].Job.State == Core.Transfers.TransferState.Paused, "the pause");
        // A server that takes the call and says nothing, until it hangs up.
        var silent = new TcpListener(IPAddress.Loopback, 0); silent.Start();
        var taken = silent.AcceptTcpClientAsync();
        var login = await LoginAsync(w, ((IPEndPoint)silent.LocalEndpoint).Port);
        var other = await taken;
        await Ui.UntilAsync(() => w.Sessions.Count == 2, "the second tab");
        w.Current.Press(Key.Tab, ModifierKeys.Control);
        Assert.Equal(first, w.Current);
        var closing = w.Dispatcher.InvokeAsync(() => w.Current.Press(Key.W, ModifierKeys.Control));
        var ask = await DialogAsync("Transfers are not finished");
        other.Close(); silent.Stop();
        await Ui.UntilAsync(() => Dialogs().Count == 2, "the message of the failed login");
        Dialogs().Single(x => x != ask).Close();
        await Ui.UntilAsync(() => w.Sessions.Count == 1, "the second tab to go");
        Click(ask, "AnswerClosetab");
        await EndAsync(closing.Task); await EndAsync(login);
        await Ui.UntilAsync(() => !m.IsConnected, "the end of the session");
        Assert.Equal((first, 1, 1), (w.Current, w.Tabs.Items.Count, w.Host.Children.Count));
    });

    [Fact]
    public Task Two_tabs_ask_one_after_the_other() => WindowTests.WithAsync(New("two"), async (w, _, _) =>
    {
        var files = New("two-files");
        File.WriteAllText(Path.Combine(files, "one"), "1"); File.WriteAllText(Path.Combine(files, "two"), "1");
        TestServer.Shell($"cd {server.Remote}; printf x > one; printf x > two");
        await ConnectAsync(w, files);
        var a = w.Current;
        Assert.True(await EndAsync(await LoginAsync(w, TestServer.Port)));
        var b = w.Sessions[1];
        await Ui.UntilAsync(() => a.Model.Local.Rows.Any(r => r.Name == "one") && b.Model.Remote.IsInFolder && b.Model.Local.Rows.Any(r => r.Name == "two"), "both tabs");
        a.Model.Transfer(a.Model.Local, [a.Model.Local.Rows.Single(r => r.Name == "one")]);
        var first = await DialogAsync("\"one\" is already there");
        b.Model.Transfer(b.Model.Local, [b.Model.Local.Rows.Single(r => r.Name == "two")]);
        await Ui.UntilAsync(() => b.Model.Transfers.Rows.Count == 1 && b.Model.Transfers.Rows[0].Job.State == Core.Transfers.TransferState.WaitingForDecision, "the second question");
        await Task.Delay(300);
        Assert.Equal([first], Dialogs());
        Assert.Equal(a, w.Current);
        // One that is taken back while it waits is never asked.
        b.Model.Transfers.Cancel(b.Model.Transfers.Rows);
        await Ui.UntilAsync(() => b.Model.Transfers.Rows[0].Job.State == Core.Transfers.TransferState.Cancelled, "the cancel");
        b.Model.Transfer(b.Model.Local, [b.Model.Local.Rows.Single(r => r.Name == "two")]);
        await Ui.UntilAsync(() => b.Model.Transfers.Rows.Count == 2 && b.Model.Transfers.Rows[1].Job.State == Core.Transfers.TransferState.WaitingForDecision, "the third question");
        first.Close();
        var second = await DialogAsync("\"two\" is already there");
        Assert.Equal(b, w.Current);
        second.Close();
        await Ui.UntilAsync(() => Dialogs().Count == 0 && b.Model.Transfers.Rows.All(r => !r.Job.State.IsActive()), "the end");
    });

    [Fact]
    public Task A_login_that_fails_leaves_no_tab_behind() => WindowTests.WithAsync(New("failing"), async (w, _, _) =>
    {
        await ConnectAsync(w, New("failing-files"));
        var first = w.Current;
        var pressing = await LoginAsync(w, 1);   // Nobody listens there.
        await Ui.UntilAsync(() => w.Sessions.Count == 2, "the new tab");
        await Ui.UntilAsync(() => Application.Current.Windows.OfType<Window>().Any(x => x is not MainWindow && x.IsLoaded), "the message");
        Application.Current.Windows.OfType<Window>().Single(x => x is not MainWindow && x.IsLoaded).Close();
        await EndAsync(pressing);
        await Ui.UntilAsync(() => w.Sessions.Count == 1, "the new tab to go");
        Assert.Equal((first, Visibility.Visible, Visibility.Collapsed), (w.Current, first.Visibility, w.Tabs.Visibility));
        Assert.True(first.Model.IsConnected);
    });

    [Fact]
    public Task Asks_for_the_editor_and_for_the_end_of_an_edit() => WindowTests.WithAsync(New("editor"), async (w, _, _) =>
    {
        TestServer.Shell($"echo b > {server.Remote}/edit-me.txt");
        await ConnectAsync(w, New("editor-files"));
        var m = w.Current.Model;
        await Ui.UntilAsync(() => m.Remote.Rows.Any(r => r.Name == "edit-me.txt"), "the file");
        var there = (ListView)w.Current.RemoteView.FindName("List");
        there.SelectedItem = m.Remote.Rows.Single(r => r.Name == "edit-me.txt");
        w.Current.RemoteView.FocusList();
        // Sorts the file and ends. It stands in for an editor.
        var program = Path.Combine(Environment.SystemDirectory, "sort.exe");
        var profile = new Profile(Path.Combine(server.Local, "editor"));
        profile.SaveState(profile.LoadState() with { Editor = program });

        async Task<Window> AskedAsync(Action<ListBox, CheckBox> answer, string button)
        {
            var pressing = w.Dispatcher.InvokeAsync(() => w.Current.Press(Key.F4, ModifierKeys.Shift));
            var ask = await DialogAsync("Which editor for \"edit-me.txt\"?");
            answer(WindowTests.All<ListBox>(ask).Single(), WindowTests.All<CheckBox>(ask).Single());
            Click(ask, button);
            Assert.True(await EndAsync(pressing.Task));
            return ask;
        }
        await AskedAsync((list, _) =>
        {
            Assert.Equal(program, ((ListBoxItem)list.SelectedItem).Tag);   // The usual one is offered first.
            Assert.Contains(list.Items.Cast<ListBoxItem>(), i => ((string)i.Tag).EndsWith("notepad.exe", StringComparison.OrdinalIgnoreCase));
        }, "AnswerCancel");
        Assert.Empty(m.Edits.Rows);
        await AskedAsync((_, _) => { }, "AnswerEdit");
        await Ui.UntilAsync(() => m.Edits.Rows.Count == 1 && m.Edits.Rows[0].IsHere, "the copy");
        Assert.Equal(program, profile.LoadState().Editor);

        var closing = w.Dispatcher.InvokeAsync(() => w.Current.Press(Key.W, ModifierKeys.Control));
        Click(await DialogAsync("\"edit-me.txt\" is open in an editor"), "AnswerCancel");
        Assert.True(await EndAsync(closing.Task));
        Assert.True(m.IsConnected);
        m.Edits.Stop(m.Edits.Rows[0]);
        Assert.Empty(m.Edits.Rows);
    });

    [Fact]
    public Task Ticks_rows_in_the_window_that_synchronises() => WindowTests.WithAsync(New("sync"), async (w, _, _) =>
    {
        var files = New("sync-files");
        TestServer.Shell($"mkdir {server.Remote}/sync");
        foreach (var n in new[] { "1.txt", "2.txt", "3.txt" }) File.WriteAllText(Path.Combine(files, n), n);
        await ConnectAsync(w, files);
        var m = w.Current.Model;
        Assert.True(await m.Remote.GoAsync(server.Remote + "/sync"));
        var pressing = w.Dispatcher.InvokeAsync(() => w.Current.Press(Key.S, ModifierKeys.Control));
        SyncWindow? sync = null;
        await Ui.UntilAsync(() => (sync = Application.Current.Windows.OfType<SyncWindow>().SingleOrDefault(x => x.IsLoaded)) is not null, "the window");
        var model = (SyncModel)sync!.DataContext;
        Click(sync, "SyncCompare");
        await Ui.UntilAsync(() => model.IsCompared && !model.IsBusy, "the list");
        var list = (ListView)sync.FindName("List");
        var all = (CheckBox)sync.FindName("AllBox");
        Assert.Equal(3, list.Items.Count);
        Assert.True(all.IsChecked);

        void Space() => list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(list)!, 0, Key.Space) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        string Ticks() => string.Concat(model.Rows.Select(r => r.IsTicked ? "x" : "."));
        list.SelectedItems.Clear(); list.SelectedItems.Add(model.Rows[0]); list.SelectedItems.Add(model.Rows[1]);
        Space();
        Assert.Equal("..x", Ticks());
        Assert.Null(all.IsChecked);
        list.SelectedItems.Clear(); list.SelectedItems.Add(model.Rows[1]); list.SelectedItems.Add(model.Rows[2]);
        Space();   // Mixed rows are all ticked first.
        Assert.Equal(".xx", Ticks());
        all.RaiseEvent(new(ButtonBase.ClickEvent));
        Assert.Equal("xxx", Ticks());
        Assert.True(all.IsChecked);
        all.RaiseEvent(new(ButtonBase.ClickEvent));
        Assert.Equal("...", Ticks());
        Assert.False(((Button)sync.FindName("RunButton")).IsEnabled);
        list.SelectedItems.Clear(); list.SelectedItems.Add(model.Rows[2]);
        Space();
        Click(sync, "SyncRun");
        Assert.True(await EndAsync(pressing.Task));   // It closes by itself.
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 1 && m.Transfers.Rows[0].Job.State == Core.Transfers.TransferState.Done, "the upload");
        Assert.Equal("3.txt", TestServer.Shell($"ls {server.Remote}/sync"));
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
