using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MacSCP.App.Models;
using MacSCP.App.Shell;
using MacSCP.Core.Files;
using MacSCP.Core.Sites;

namespace MacSCP.App.Views;

/// <summary>
/// The commander window. One table of commands feeds the toolbar, the key bar, the menus and the keyboard, so they
/// cannot disagree.
/// </summary>
public partial class MainWindow : Window
{
    private sealed record Command(string Label, string? Glyph, Key Key, ModifierKeys Modifiers, Func<bool> Can, Func<Task> Run, Func<bool>? IsOn = null)
    {
        public string Shortcut => Key == Key.None ? "" : (Modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") + (Modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") + (Modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "")
            + Key switch { Key.Delete => "Del", Key.Back => "Backspace", Key.OemPipe or Key.OemBackslash => "\\", Key.Insert => "Ins", var k => k.ToString() };
    }

    private readonly Profile _profile;
    private readonly MainModel _model;
    private readonly List<(Command Command, Button Control)> _buttons = [];
    private readonly EventHandler _update;
    private readonly Command[] _commands;
    private bool _leaving;

    public MainWindow(Profile profile, bool askLogin = true)
    {
        InitializeComponent();
        _profile = profile;
        _model = new MainModel(profile, new Dialogs(this), new RecycleBin(), SynchronizationContext.Current!);
        DataContext = _model;
        LocalView.Attach(_model, _model.Local);
        RemoteView.Attach(_model, _model.Remote);
        LocalView.LoginRequested += () => _ = LoginAsync();
        RemoteView.LoginRequested += () => _ = LoginAsync();
        RemoteView.ReconnectRequested += () => _ = _model.ReconnectAsync();

        bool Folder() => Pane.IsInFolder;
        bool Some() => Folder() && Pane.Selected.Count > 0;
        bool Both() => Some() && _model.Local.IsInFolder && _model.Remote.IsInFolder && !_model.IsLost;
        bool Jobs() => this.Jobs.SelectedItems.Count > 0;
        Command login = new("New session", "\uE836", Key.N, ModifierKeys.Control, () => !_model.IsConnecting, LoginAsync);
        Command disconnect = new("Disconnect", "\uE8CD", Key.D, ModifierKeys.Control | ModifierKeys.Shift, () => _model.IsConnected, async () => { if (_model.ConfirmLeaving("Disconnect")) await _model.DisconnectAsync(); });
        Command refresh = new("Refresh", "\uE72C", Key.R, ModifierKeys.Control, () => Pane.HasSource, async () => await Pane.RefreshAsync());
        Command copy = new("Copy", null, Key.F5, 0, Both, () => { _model.Transfer(Pane, Pane.Selected); return Task.CompletedTask; });
        Command upload = new("Upload", "\uE898", Key.None, 0, () => _model.Local.Selected.Count > 0 && _model.Local.IsInFolder && _model.Remote.IsInFolder && !_model.IsLost, () => { _model.Transfer(_model.Local, _model.Local.Selected); return Task.CompletedTask; });
        Command download = new("Download", "\uE896", Key.None, 0, () => _model.Remote.Selected.Count > 0 && _model.Local.IsInFolder && !_model.IsLost, () => { _model.Transfer(_model.Remote, _model.Remote.Selected); return Task.CompletedTask; });
        Command move = new("Move", null, Key.F6, 0, Both, () => { _model.Transfer(Pane, Pane.Selected, move: true); return Task.CompletedTask; });
        Command rename = new("Rename", "\uE8AC", Key.F2, 0, () => Folder() && View.Current is { IsParent: false }, () => _model.RenameAsync(Pane, View.Current!));
        Command folder = new("New folder", "\uE8F4", Key.F7, 0, Folder, () => _model.NewFolderAsync(Pane));
        Command delete = new("Delete", "\uE74D", Key.F8, 0, Some, () => _model.DeleteAsync(Pane, Pane.Selected));
        Command properties = new("Properties", "\uE946", Key.F9, 0, Some, () => _model.PropertiesAsync(Pane, Pane.Selected));
        Command hidden = new("Hidden files", "\uE7B3", Key.H, ModifierKeys.Control | ModifierKeys.Alt, () => true, () => { _model.Local.ShowHidden = _model.Remote.ShowHidden = !_model.Remote.ShowHidden; UpdateButtons(null, EventArgs.Empty); return Task.CompletedTask; }, () => _model.Remote.ShowHidden);
        Command quit = new("Quit", null, Key.F10, 0, () => true, () => { Close(); return Task.CompletedTask; });
        Command pause = new("Pause", "\uE769", Key.None, 0, () => Jobs() && Picked.Any(r => r.Job.State is Core.Transfers.TransferState.Running or Core.Transfers.TransferState.Queued), () => { _model.Transfers.Pause(Picked); return Task.CompletedTask; });
        Command resume = new("Continue", "\uE768", Key.None, 0, () => Jobs() && Picked.Any(r => r.Job.State is Core.Transfers.TransferState.Paused or Core.Transfers.TransferState.Failed or Core.Transfers.TransferState.Cancelled), () => { _model.Transfers.Continue(Picked); return Task.CompletedTask; });
        Command cancel = new("Cancel", "\uE711", Key.None, 0, () => Jobs() && Picked.Any(r => r.Job.State is not (Core.Transfers.TransferState.Done or Core.Transfers.TransferState.Skipped or Core.Transfers.TransferState.Cancelled)), () => { _model.Transfers.Cancel(Picked); return Task.CompletedTask; });
        Command clear = new("Clear finished", "\uEA99", Key.None, 0, () => _model.Transfers.HasFinished, () => { _model.Transfers.ClearFinished(); return Task.CompletedTask; });

        _commands =
        [
            login, disconnect, refresh, copy, move, rename, folder, delete, properties, hidden, quit,
            delete with { Key = Key.Delete }, properties with { Key = Key.Enter, Modifiers = ModifierKeys.Alt },
            new("Parent folder", null, Key.Back, 0, () => true, async () => await Pane.UpAsync()),
            new("Parent folder", null, Key.Up, ModifierKeys.Alt, () => true, async () => await Pane.UpAsync()),
            new("Root folder", null, Key.OemPipe, ModifierKeys.Control, () => Pane.HasSource, async () => await Pane.RootAsync()),
            new("Root folder", null, Key.OemBackslash, ModifierKeys.Control, () => Pane.HasSource, async () => await Pane.RootAsync()),
            new("Home folder", null, Key.H, ModifierKeys.Control, () => Pane.HasSource, async () => await Pane.HomeAsync()),
            new("Back", null, Key.Left, ModifierKeys.Alt, () => true, async () => await Pane.BackAsync()),
            new("Forward", null, Key.Right, ModifierKeys.Alt, () => true, async () => await Pane.ForwardAsync()),
            new("Go to a path", null, Key.L, ModifierKeys.Control, () => Pane.HasSource, () => { View.FocusPath(); return Task.CompletedTask; }),
            new("Mark", null, Key.Insert, 0, () => true, () => { View.MarkAndMoveOn(); return Task.CompletedTask; }),
            new("Select all", null, Key.A, ModifierKeys.Control, () => true, () => { View.SelectAll(); return Task.CompletedTask; }),
            new("Open", null, Key.Enter, 0, () => View.Current is not null, () => View.OpenAsync(View.Current!)),
            new("Other pane", null, Key.Tab, 0, () => true, () => { SwitchPane(); return Task.CompletedTask; }),
            new("Transfers", null, Key.Q, ModifierKeys.Control, () => true, () => { this.Jobs.Focus(); return Task.CompletedTask; }),
            .. new[] { SortColumn.Name, SortColumn.Extension, SortColumn.Modified, SortColumn.Size, SortColumn.Rights }.Select((c, i) =>
                new Command("Sort", null, Key.F3 + i, ModifierKeys.Control, () => true, () => { Pane.Sort(c); return Task.CompletedTask; })),
        ];

        foreach (var group in new Command[][] { [login, disconnect], [refresh], [upload, download], [folder, rename, properties, delete], [hidden] })
        {
            if (Toolbar.Children.Count > 0) Toolbar.Children.Add(new Separator { Style = (Style)FindResource("Gap") });
            foreach (var c in group) Toolbar.Children.Add(Button(c, c.Label, c.Glyph, "Tool"));
        }
        foreach (var c in new[] { pause, resume, cancel, clear }) QueueButtons.Children.Add(Button(c, c.Label, c.Glyph, "Queue", new Thickness(7, 3, 7, 3)));
        foreach (var c in new[] { rename, copy, move, folder, delete, properties, quit }) Keys.Children.Add(Button(c, $"{c.Shortcut} {c.Label}", null, "Key", new Thickness(4, 3, 4, 3)));

        LocalView.List.ContextMenu = Menu(upload, move, null, folder, rename, delete, properties, null, refresh);
        RemoteView.List.ContextMenu = Menu(download, move, null, folder, rename, delete, properties, null, refresh);
        this.Jobs.ContextMenu = Menu(pause, resume, cancel, null, clear);
        this.Jobs.KeyDown += (_, e) => { if (e.Key == Key.Delete) { _model.Transfers.Cancel(Picked); e.Handled = true; } };

        CommandManager.RequerySuggested += _update = UpdateButtons;   // WPF keeps only a weak reference to it.
        _model.PropertyChanged += (_, _) => UpdateButtons(null, EventArgs.Empty);
        _model.Transfers.PropertyChanged += (_, _) => UpdateButtons(null, EventArgs.Empty);
        PreviewKeyDown += OnKey;
        Restore();
        Loaded += async (_, _) => await StartAsync(askLogin);
    }

    private PaneModel Pane => _model.Active;
    private PaneView View => Pane.Side == Side.Local ? LocalView : RemoteView;
    private IEnumerable<TransferRow> Picked => Jobs.SelectedItems.Cast<TransferRow>();

    private async Task StartAsync(bool askLogin)
    {
        var last = _profile.LoadState().LocalFolder;
        if (last.Length == 0 || !await _model.Local.GoAsync(last)) await _model.Local.HomeAsync();
        LocalView.FocusList();
        if (askLogin) await LoginAsync();
    }

    // ---- commands

    private Button Button(Command c, string text, string? glyph, string place, Thickness? padding = null)
    {
        var b = new Button { Content = text, Tag = glyph, Style = (Style)FindResource("Flat"), ToolTip = c.Shortcut.Length > 0 ? $"{c.Label} ({c.Shortcut})" : c.Label, Focusable = false };
        if (padding is { } p) b.Padding = p;
        if (place == "Key") b.HorizontalContentAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetAutomationId(b, place + c.Label.Replace(" ", ""));
        AutomationProperties.SetName(b, c.Label);
        b.Click += async (_, _) => { if (c.Can()) await c.Run(); };
        _buttons.Add((c, b));
        return b;
    }

    private ContextMenu Menu(params Command?[] commands)
    {
        var menu = new ContextMenu();
        foreach (var c in commands)
        {
            if (c is null) { menu.Items.Add(new Separator()); continue; }
            var item = new MenuItem { Header = c.Label, InputGestureText = c.Shortcut };
            item.Click += async (_, _) => { if (c.Can()) await c.Run(); };
            menu.Opened += (_, _) => item.IsEnabled = c.Can();
            menu.Items.Add(item);
        }
        return menu;
    }

    private void UpdateButtons(object? s, EventArgs e)
    {
        foreach (var (c, b) in _buttons)
        {
            b.IsEnabled = c.Can();
            if (c.IsOn is null) continue;
            if (c.IsOn()) b.SetResourceReference(BackgroundProperty, "Idle"); else b.ClearValue(BackgroundProperty);
            AutomationProperties.SetItemStatus(b, c.IsOn() ? "on" : "off");
        }
    }

    private void OnKey(object s, KeyEventArgs e) => e.Handled = Press(e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers);

    /// <summary>True when the key was a command here, even one that cannot run now.</summary>
    internal bool Press(Key key, ModifierKeys modifiers)
    {
        bool inList = LocalView.List.IsKeyboardFocusWithin || RemoteView.List.IsKeyboardFocusWithin;
        // Keys that mean something else in a text box, on a button or in the queue act only on the file lists.
        bool everywhere = key is >= Key.F1 and <= Key.F12 || modifiers.HasFlag(ModifierKeys.Control) && key is Key.N or Key.R or Key.Q or Key.L or Key.D || modifiers == (ModifierKeys.Control | ModifierKeys.Alt);
        if (!inList && !(key == Key.Tab && modifiers == 0 && Jobs.IsKeyboardFocusWithin) && !(everywhere && Keyboard.FocusedElement is not TextBox)) return false;
        var command = _commands.FirstOrDefault(c => c.Key == key && c.Modifiers == modifiers);
        if (command is null) return false;
        if (command.Can()) Run(command);
        return true;
    }

    private static async void Run(Command command) => await command.Run();

    private void SwitchPane() { if (Pane.Side == Side.Local && _model.Remote.HasSource) RemoteView.FocusList(); else LocalView.FocusList(); }

    private async Task LoginAsync()
    {
        var model = new LoginModel(_profile.Sites, new Dialogs(this));
        var window = new LoginWindow(model) { Owner = this };
        if (window.ShowDialog() != true || window.Choice is not { } choice) return;
        // One window is one server, so the next server gets its own window. DEFER(W-tabs)
        if (_model.IsConnected)
        {
            var other = new MainWindow(_profile, askLogin: false) { Left = Left + 32, Top = Top + 32, WindowState = WindowState.Normal };
            other.Show();
            await other.ConnectAsync(choice);
        }
        else await ConnectAsync(choice);
    }

    private async Task ConnectAsync((Site Site, string? Secret, bool IsSaved) choice)
    {
        if (await _model.ConnectAsync(choice.Site, choice.Secret, choice.IsSaved)) RemoteView.FocusList();
    }

    private void OnJobsSize(object s, SizeChangedEventArgs e)
    {
        double others = ((GridView)Jobs.View).Columns.Where(c => c != TargetColumn).Sum(c => c.ActualWidth > 0 ? c.ActualWidth : c.Width);
        TargetColumn.Width = Math.Max(120, Jobs.ActualWidth - others - SystemParameters.VerticalScrollBarWidth - 6);
    }

    // ---- window

    private void Restore()
    {
        var state = _profile.LoadState();
        _model.Local.ShowHidden = _model.Remote.ShowHidden = state.ShowHidden;
        (Width, Height) = (Math.Clamp(state.Width, MinWidth, 8000), Math.Clamp(state.Height, MinHeight, 8000));
        // The screen it was on last time may be gone.
        bool visible = state.Left + 100 < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth && state.Left + Width > SystemParameters.VirtualScreenLeft + 100
                    && state.Top >= SystemParameters.VirtualScreenTop && state.Top + 50 < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight;
        if (visible) (WindowStartupLocation, Left, Top) = (WindowStartupLocation.Manual, state.Left, state.Top);
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (state.Maximized) WindowState = WindowState.Maximized;
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_leaving) return;
        e.Cancel = true;
        if (!_model.ConfirmLeaving("Quit")) return;
        _leaving = true;
        var r = RestoreBounds;
        _profile.SaveState(new() { Left = r.Left, Top = r.Top, Width = r.Width, Height = r.Height, Maximized = WindowState == WindowState.Maximized, ShowHidden = _model.Local.ShowHidden, LocalFolder = _model.Local.Path });
        CommandManager.RequerySuggested -= _update;
        Hide();
        // Part files are closed properly before the process ends. A server that no longer answers must not keep it alive.
        await Task.WhenAny(_model.DisconnectAsync(), Task.Delay(TimeSpan.FromSeconds(8)));
        Close();
    }
}
