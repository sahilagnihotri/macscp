using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using MacSCP.App.Models;
using MacSCP.App.Views;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

/// <summary>The real window in this process, without a server. It never takes the focus away from what the user is doing.</summary>
public sealed class WindowTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("macscp-app-").FullName;
    private string Files => Path.Combine(_root, "files");

    public WindowTests()
    {
        Directory.CreateDirectory(Path.Combine(Files, "sub"));
        for (int i = 0; i < 40; i++) File.WriteAllText(Path.Combine(Files, $"f{i}"), "");
        new Profile(_root).SaveState(new() { LocalFolder = Files, Left = 100, Top = 100, Width = 1000, Height = 640 });
    }

    public void Dispose() => Directory.Delete(_root, true);

    private static readonly SemaphoreSlim OneWindow = new(1);   // Two windows would take the focus from each other.

    private Task WithAsync(Func<MainWindow, ListView, PaneModel, Task> test) => WithAsync(_root, test);

    internal static Task WithAsync(string root, Func<MainWindow, ListView, PaneModel, Task> test) => Ui.RunAsync(async () =>
    {
        await OneWindow.WaitAsync();
        MainWindow? w = null;
        try
        {
            w = new MainWindow(new Profile(root), askLogin: false) { ShowActivated = false, ShowInTaskbar = false };
            w.Show();
            var list = (ListView)w.Current.LocalView.FindName("List");
            var pane = w.Current.Model.Local;
            await Ui.UntilAsync(() => pane.Rows.Count > 0 && list.ItemContainerGenerator.ContainerFromIndex(0) is not null, "the first folder");
            Assert.Equal([w], Application.Current.Windows.Cast<Window>());
            w.Current.LocalView.FocusList();
            Assert.True(list.IsKeyboardFocusWithin, "The list did not take the keyboard");
            await test(w, list, pane);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);   // Now, in case something still keeps the test from ending.
            // Without a connection and without dialogs the window closes and asks nothing.
            // Again and again: an attempt to connect that ends only now opens one more dialog, and nobody would answer it.
            var sessions = w?.Sessions.Select(s => s.Model).ToList() ?? [];
            var ending = Task.WhenAll(sessions.Select(m => m.DisconnectAsync()));
            for (int i = 0; i < 100 && (i == 0 || !ending.IsCompleted || sessions.Any(m => m.IsConnecting)); i++)
            {
                foreach (var open in Application.Current.Windows.Cast<Window>().Where(o => o != w).ToList()) open.Close();
                await Task.Delay(100);
            }
            throw;
        }
        finally { w?.Close(); OneWindow.Release(); }
    });

    private static string Cursor => ((Keyboard.FocusedElement as ListViewItem)?.Content as Row)?.Name ?? "none";

    private static void Raise(Key key)
    {
        var target = (UIElement)Keyboard.FocusedElement;
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        target.RaiseEvent(e);
        Assert.True(e.Handled, key + " was not taken");
    }

    [Fact]
    public Task All_buttons_fit_in_one_row() => WithAsync((w, _, _) =>
    {
        w.Width = new AppState().Width;
        w.UpdateLayout();
        Assert.Single(w.Current.Toolbar.Children.OfType<Button>().Select(b => Math.Round(b.TranslatePoint(default, w).Y + b.ActualHeight / 2)).Distinct());
        return Task.CompletedTask;
    });

    [Fact]
    public Task Marks_with_Ins_and_selects_all_but_the_way_up() => WithAsync((w, list, pane) =>
    {
        Assert.Equal("..", Cursor);
        Raise(Key.Insert);   // ".." cannot be marked.
        Assert.Empty(list.SelectedItems);
        Assert.Equal("sub", Cursor);
        Raise(Key.Insert); Raise(Key.Insert); Raise(Key.Insert);
        Assert.Equal(["sub", "f0", "f1"], pane.Selected.Select(r => r.Name));
        Assert.Equal("f2", Cursor);
        Assert.True(w.Current.Press(Key.A, ModifierKeys.Control));
        Assert.Equal(41, pane.Selected.Count);
        Assert.Equal(41, list.SelectedItems.Count);
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_refresh_keeps_the_cursor_and_the_selection() => WithAsync(async (w, list, pane) =>
    {
        for (int i = 0; i < 30; i++) Raise(Key.Insert);
        var (cursor, selected) = (Cursor, pane.Selected.Count);
        Assert.Equal("f28", cursor);
        await pane.RefreshAsync();
        Assert.Equal(cursor, Cursor);
        Assert.Equal(selected, pane.Selected.Count);
        // The row under the cursor goes away: the next one takes its place.
        File.Delete(Path.Combine(Files, "f28"));
        await pane.RefreshAsync();
        Assert.Equal("f29", Cursor);
        pane.Sort(SortColumn.Name);
        Assert.Equal("f29", Cursor);
    });

    [Fact]
    public Task A_refresh_counts_a_large_selection_once() => WithAsync(async (w, list, pane) =>
    {
        w.Current.LocalView.SelectAll();
        int counted = 0;
        pane.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PaneModel.Status)) counted++; };
        await pane.RefreshAsync();
        Assert.Equal(2, counted);   // The new list, then its selection. One by one it would be 41 more.
        Assert.Equal(41, pane.Selected.Count);
        Assert.Equal(41, list.SelectedItems.Count);
        Assert.StartsWith("41 of 41", pane.Status);
    });

    [Fact]
    public Task Enter_and_Backspace_walk_the_tree() => WithAsync(async (w, _, pane) =>
    {
        w.Current.Press(Key.Insert, 0);
        Raise(Key.Enter);
        await Ui.UntilAsync(() => pane.Path.EndsWith("sub") && !pane.IsBusy, "the folder to open");
        Raise(Key.Back);
        await Ui.UntilAsync(() => pane.Path == Files && !pane.IsBusy, "the parent folder");
        Assert.Equal("sub", Cursor);
        w.Current.Press(Key.Left, ModifierKeys.Alt);
        await Ui.UntilAsync(() => pane.Path.EndsWith("sub"), "going back");
    });

    [Fact]
    public Task Keys_in_a_text_box_stay_there() => WithAsync((w, list, pane) =>
    {
        w.Current.Press(Key.L, ModifierKeys.Control);
        Assert.IsType<TextBox>(Keyboard.FocusedElement);
        foreach (var key in new[] { Key.Delete, Key.Back, Key.F8, Key.Insert, Key.Enter, Key.F2 }) Assert.False(w.Current.Press(key, 0), key.ToString());
        Assert.False(w.Current.Press(Key.A, ModifierKeys.Control));
        return Task.CompletedTask;
    });

    private static void MouseDown(UIElement target)
    {
        foreach (var kind in new[] { Mouse.PreviewMouseDownEvent, Mouse.MouseDownEvent })
            target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = kind });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_click_takes_the_row_under_the_mouse_and_scrolls_nothing(bool onRow) => WithAsync(async (w, list, pane) =>
    {
        for (int i = 0; i < 300; i++) File.WriteAllText(Path.Combine(Files, "sub", $"n{i}"), "");
        await pane.GoAsync(Path.Combine(Files, "sub"));
        var scroll = All<ScrollViewer>(list).First();
        // Asked again when needed: WPF can drop a request that comes while it still carries out the one before.
        await Ui.UntilAsync(() => { if (scroll.VerticalOffset <= 200) list.ScrollIntoView(pane.Rows[^1]); Pump(); return scroll.VerticalOffset > 200; }, "the list to scroll");
        w.Current.LocalView.FocusPath();
        var m = w.Current.Model;
        m.Active = m.Remote;
        double before = scroll.VerticalOffset;
        Assert.True(before > 200);
        MouseDown(onRow ? All<ListViewItem>(list).Single(r => (r.Content as Row)?.Name == "n296") : scroll);
        Pump();
        Assert.Equal(before, scroll.VerticalOffset);
        Assert.True(list.IsKeyboardFocusWithin);
        Assert.True(pane.IsActive);
        if (!onRow) return;
        Assert.Equal(["n296"], pane.Selected.Select(r => r.Name));
        Assert.Equal("n296", Cursor);
    });

    /// <summary>A folder is read again after each transfer, also while someone looks further down.</summary>
    [Theory, InlineData(true), InlineData(false)]
    public Task A_refresh_leaves_the_list_where_it_was(bool focused) => WithAsync(async (w, list, pane) =>
    {
        for (int i = 0; i < 300; i++) File.WriteAllText(Path.Combine(Files, "sub", $"n{i:000}"), "");
        await pane.GoAsync(Path.Combine(Files, "sub"));
        w.Current.LocalView.FocusList();
        Assert.Equal("..", Cursor);
        if (!focused) { w.Current.LocalView.FocusPath(); w.Current.Model.Active = w.Current.Model.Remote; }
        var scroll = All<ScrollViewer>(list).First();
        await Ui.UntilAsync(() => { if (scroll.VerticalOffset != 150) scroll.ScrollToVerticalOffset(150); Pump(); return scroll.VerticalOffset == 150; }, "the list to scroll");
        await pane.RefreshAsync();
        Pump();
        Assert.Equal(150, scroll.VerticalOffset);
        if (focused) Assert.Equal("..", Cursor);
        // Another order shows the cursor.
        pane.Sort(SortColumn.Size);
        Pump();
        Assert.Equal(0, scroll.VerticalOffset);
        pane.Sort(SortColumn.Name);
        // A cursor that can be seen stays in sight, also when other files push it down.
        await pane.RefreshAsync("n250");
        w.Current.LocalView.FocusList();
        Pump();
        Assert.Equal("n250", Cursor);
        if (!focused) { w.Current.LocalView.FocusPath(); w.Current.Model.Active = w.Current.Model.Remote; }
        for (int i = 0; i < 100; i++) File.WriteAllText(Path.Combine(Files, "sub", $"a{i:000}"), "");
        await pane.RefreshAsync();
        Pump();
        Assert.Equal("n250", ((Row)list.Items[351]).Name);
        Assert.InRange(351, scroll.VerticalOffset, scroll.VerticalOffset + scroll.ViewportHeight);
        // Another folder starts at its top.
        await pane.GoAsync(Files);
        Pump();
        Assert.Equal(0, scroll.VerticalOffset);
    });

    [Fact]
    public Task A_typed_path_is_opened_and_a_wrong_one_is_explained() => WithAsync(async (w, list, pane) =>
    {
        var box = (TextBox)w.Current.LocalView.FindName("PathBox");
        void Type(string text, Key key)
        {
            w.Current.Press(Key.L, ModifierKeys.Control);
            if (!box.IsKeyboardFocusWithin) box.Focus();
            box.SetCurrentValue(TextBox.TextProperty, text);   // As typing does: it leaves the binding alone.
            box.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(box)!, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
        }
        Type("sub", Key.Enter);
        await Ui.UntilAsync(() => pane.Path.EndsWith("sub") && box.Text == pane.Path && list.IsKeyboardFocusWithin, "the typed folder");
        Type("nowhere", Key.Enter);
        await Ui.UntilAsync(() => pane.Error is not null, "an explanation");
        Assert.EndsWith("sub", pane.Path);
        Assert.Equal("nowhere", box.Text);   // It can be corrected.
        Type("other", Key.Escape);
        Assert.Equal(pane.Path, box.Text);
        Assert.True(list.IsKeyboardFocusWithin);
        All<Button>(w.Current.LocalView).Single(b => AutomationProperties.GetName(b) == "Close message").RaiseEvent(new(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Null(pane.Error);
    });

    [Fact]
    public Task A_screen_reader_hears_the_present_state_of_a_transfer() => WithAsync((w, _, _) =>
    {
        var row = new TransferRow(new(Guid.NewGuid(), new(TransferDirection.Upload, @"C:\a", "/a")));
        (w.Current.Model).Transfers.Rows.Add(row);
        Pump();
        var item = (ListViewItem)w.Current.Jobs.ItemContainerGenerator.ContainerFromItem(row);
        Assert.Equal("Upload a, Waiting", AutomationProperties.GetName(item));
        row.Update(row.Job with { State = TransferState.Failed, Reason = "disk full" });
        Pump();
        Assert.Equal("Upload a, Failed: disk full", AutomationProperties.GetName(item));
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(null, "Paused at 0%", false)]
    [InlineData("no connection", "Paused at 0%: no connection", true)]
    public void A_transfer_that_was_paused_for_a_reason_says_so(string? reason, string state, bool problem)
    {
        var row = new TransferRow(new(Guid.NewGuid(), new(TransferDirection.Upload, @"C:\a", "/a")) { State = TransferState.Paused, Reason = reason });
        Assert.Equal((state, problem), (row.State, row.IsProblem));
    }

    /// <summary>What a screen reader is told to read while an action runs.</summary>
    private static async Task<string> HeardAsync(Window w, Func<Task> action)
    {
        var heard = new TaskCompletionSource<string>();
        var window = new WindowInteropHelper(w).Handle;
        AutomationEventHandler listen = (s, _) => heard.TrySetResult(((AutomationElement)s).Current.Name);
        // A client of UI Automation must not be on the thread of the window it looks at.
        await Task.Run(() => Automation.AddAutomationEventHandler(AutomationElementIdentifiers.LiveRegionChangedEvent, AutomationElement.FromHandle(window), TreeScope.Subtree, listen));
        try
        {
            await action();
            await Ui.UntilAsync(() => heard.Task.IsCompleted, "something to be read out");
            return await heard.Task;
        }
        finally { await Task.Run(() => Automation.RemoveAutomationEventHandler(AutomationElementIdentifiers.LiveRegionChangedEvent, AutomationElement.FromHandle(window), listen)); }
    }

    [Fact]
    public Task A_screen_reader_hears_an_error_in_a_pane() => WithAsync(async (w, _, pane) =>
        Assert.Contains("nowhere", await HeardAsync(w, () => pane.GoAsync(Path.Combine(Files, "nowhere")))));

    [Fact]
    public Task A_screen_reader_hears_what_is_wrong_with_a_login() => WithAsync(async (w, _, _) =>
    {
        var model = new LoginModel(new Profile(_root).Sites, new FakeDialogs());
        var login = new LoginWindow(model) { ShowActivated = false, ShowInTaskbar = false };
        login.Show();
        try { Assert.Equal("Enter the name or address of the server.", await HeardAsync(login, () => { model.Login(); return Task.CompletedTask; })); }
        finally { login.Close(); }
    });

    [Fact]
    public Task A_screen_reader_hears_why_a_name_is_refused() => WithAsync(async (w, _, _) =>
    {
        var asked = w.Dispatcher.InvokeAsync(() => new Dialogs(w).AskText("Rename", "New name", "a", "Rename", n => n == "a?" ? "a question mark is not allowed" : null));
        await Ui.UntilAsync(() => w.OwnedWindows.Count == 1 && w.OwnedWindows[0]!.IsLoaded, "the question");
        var ask = w.OwnedWindows[0]!;
        try { Assert.Equal("A question mark is not allowed.", await HeardAsync(ask, () => { All<TextBox>(ask).Single().Text = "a?"; return Task.CompletedTask; })); }
        finally { ask.Close(); }
        Assert.Null(await asked);
    });

    [Fact]
    public Task Buttons_are_on_only_when_they_can_do_something() => WithAsync((w, list, pane) =>
    {
        Button Find(string id) => All<Button>(w).Single(b => AutomationProperties.GetAutomationId(b) == id);
        CommandManager.InvalidateRequerySuggested();
        list.SelectedItems.Clear();
        Pump();
        Assert.True(Find("ToolNewfolder").IsEnabled);
        foreach (var id in new[] { "ToolDelete", "ToolUpload", "ToolDownload", "ToolDisconnect", "KeyCopy", "KeyMove", "KeyDelete", "QueuePause", "QueueClearfinished" }) Assert.False(Find(id).IsEnabled, id);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();   // WPF holds the handler that updates the buttons only weakly.
        list.SelectedIndex = 2;
        CommandManager.InvalidateRequerySuggested(); Pump();
        Assert.True(Find("ToolDelete").IsEnabled);
        Assert.False(Find("KeyCopy").IsEnabled);   // There is no server to copy to.
        Assert.Equal("on", AutomationProperties.GetItemStatus(Find("ToolHiddenfiles")));
        w.Current.Press(Key.H, ModifierKeys.Control | ModifierKeys.Alt);
        Assert.Equal("off", AutomationProperties.GetItemStatus(Find("ToolHiddenfiles")));
        Assert.False(pane.ShowHidden);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Only_the_row_under_a_drag_is_framed() => WithAsync((w, list, _) =>
    {
        var rows = All<ListViewItem>(list).ToList();
        Assert.True(rows.Count > 5);
        Assert.DoesNotContain(rows, PaneView.GetIsDropTarget);
        var ink = ((SolidColorBrush)w.FindResource("Ink")).Color;
        Color Frame(ListViewItem r) => ((SolidColorBrush)((Border)VisualTreeHelper.GetChild(r, 0)).BorderBrush).Color;
        Assert.DoesNotContain(rows, r => Frame(r) == ink);
        PaneView.SetIsDropTarget(rows[1], true);
        Assert.Equal([rows[1]], rows.Where(r => Frame(r) == ink));
        return Task.CompletedTask;
    });

    [Fact]
    public async Task Closing_remembers_the_window()
    {
        await WithAsync(async (w, _, pane) => { await pane.GoAsync(Path.Combine(Files, "sub")); w.Width = 900; });
        await Ui.UntilAsync(() => new Profile(_root).LoadState().LocalFolder.EndsWith("sub"), "the state file");
        Assert.Equal(900, new Profile(_root).LoadState().Width);
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    [InlineData("Contrast")]
    public Task Every_theme_has_every_colour_and_text_can_be_read(string name) => Ui.RunAsync(() =>
    {
        ResourceDictionary Load(string n) => new() { Source = new($"pack://application:,,,/MacSCP;component/Themes/{n}.xaml") };
        var (theme, light) = (Load(name), Load("Light"));
        Assert.Equal(light.Keys.Cast<string>().Order(), theme.Keys.Cast<string>().Order());
        (string Ink, string Paper)[] pairs =
        [
            ("Ink", "Paper"), ("Ink", "Frame"), ("Ink", "Idle"), ("Quiet", "Paper"), ("Quiet", "Frame"), ("IdleInk", "Idle"), ("Alarm", "Paper"), ("Alarm", "AlarmTint"), ("Alarm", "Frame"),
            ("BarInk", "Here"), ("BarInk", "There"), ("ChosenInk", "HereTint"), ("ChosenInk", "ThereTint"), ("ChosenInk", "ChosenIdle"), ("ChosenAlarm", "HereTint"), ("ChosenAlarm", "ChosenIdle"),
        ];
        if (name == "Contrast")
        {
            // Its colours come from the user, so what counts is that ink and paper are two that Windows keeps apart.
            object System(string key)
            {
                var colour = ((SolidColorBrush)theme[key]).ReadLocalValue(SolidColorBrush.ColorProperty);
                return ((DynamicResourceExtension)TypeDescriptor.GetConverter(colour).ConvertTo(colour, typeof(MarkupExtension))!).ResourceKey;
            }
            foreach (var (ink, paper) in pairs)
                Assert.True((System(ink), System(paper)) is var p && (p == (SystemColors.WindowTextColorKey, SystemColors.WindowColorKey) || p == (SystemColors.HighlightTextColorKey, SystemColors.HighlightColorKey)), $"{ink} on {paper}: {p}");
            foreach (var chosen in new[] { "HereTint", "ThereTint", "ChosenIdle" }) Assert.NotEqual(System("Paper"), System(chosen));
            return Task.CompletedTask;
        }
        double Light(string key)
        {
            var c = ((SolidColorBrush)theme[key]).Color;
            static double Part(byte v) { double x = v / 255.0; return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
            return 0.2126 * Part(c.R) + 0.7152 * Part(c.G) + 0.0722 * Part(c.B);
        }
        foreach (var (ink, paper) in pairs)
        {
            var (a, b) = (Light(ink), Light(paper));
            double contrast = (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
            Assert.True(contrast >= 4.5, $"{ink} on {paper}: {contrast:0.00}");
        }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Selected_rows_and_the_active_bar_stand_out_with_a_contrast_theme(bool active) => WithAsync((w, list, pane) =>
    {
        w.Resources.MergedDictionaries.Add(new() { Source = new("pack://application:,,,/MacSCP;component/Themes/Contrast.xaml") });
        list.SelectedIndex = 1;
        if (!active) w.Current.Jobs.Focus();
        Pump();
        var row = (ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(1);
        Assert.Equal(active, System.Windows.Controls.Primitives.Selector.GetIsSelectionActive(row));
        static Color Of(Brush b) => ((SolidColorBrush)b).Color;
        Assert.Equal(SystemColors.HighlightColor, Of(((Border)VisualTreeHelper.GetChild(row, 0)).Background));
        Assert.All(All<TextBlock>(row).Where(t => t.Text.Length > 0), t => Assert.Equal(SystemColors.HighlightTextColor, Of(t.Foreground)));
        Assert.Equal(SystemColors.HighlightColor, Of(((Border)w.Current.LocalView.FindName("Bar")).Background));
        Assert.Equal(SystemColors.HighlightTextColor, Of(w.Current.LocalView.Foreground));
        var hidden = All<Button>(w).Single(b => AutomationProperties.GetAutomationId(b) == "ToolHiddenfiles");
        (Color, Color) Shown() => (((Border)VisualTreeHelper.GetChild(hidden, 0)).Background is SolidColorBrush b ? b.Color : default, Of(All<TextBlock>(hidden).First().Foreground));
        pane.ShowHidden = w.Current.Model.Remote.ShowHidden = true; CommandManager.InvalidateRequerySuggested(); Pump();
        Assert.Equal((SystemColors.HighlightColor, SystemColors.HighlightTextColor), Shown());
        w.Current.Press(Key.H, ModifierKeys.Control | ModifierKeys.Alt); Pump();
        Assert.Equal((Colors.Transparent, SystemColors.WindowTextColor), Shown());
        return Task.CompletedTask;
    });

    private static void Pump() => System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

    internal static IEnumerable<T> All<T>(DependencyObject o) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
        {
            var c = VisualTreeHelper.GetChild(o, i);
            if (c is T t) yield return t;
            foreach (var below in All<T>(c)) yield return below;
        }
    }
}
