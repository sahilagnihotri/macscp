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
/// One session: this PC, one server and the transfers between them. One table of commands feeds the toolbar, the key bar, the menus and the keyboard, so they
/// cannot disagree.
/// </summary>
public partial class SessionView : UserControl
{
    private sealed record Command(string Label, string? Glyph, Key Key, ModifierKeys Modifiers, Func<bool> Can, Func<Task> Run, Func<bool>? IsOn = null)
    {
        public string Shortcut => Key == Key.None ? "" : (Modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") + (Modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") + (Modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "")
            + Key switch { Key.Delete => "Del", Key.Back => "Backspace", Key.OemPipe or Key.OemBackslash => "\\", Key.Insert => "Ins", Key.Add => "Num +", Key.Subtract => "Num -", Key.Multiply => "Num *", var k => k.ToString() };
    }

    private readonly MainWindow _host;
    private readonly MainModel _model;
    private readonly List<(Command Command, Button Control)> _buttons = [];
    private readonly EventHandler _update;
    private readonly Command[] _commands;

    internal SessionView(MainWindow host, Profile profile, AppState state)
    {
        InitializeComponent();
        _host = host;
        // A question belongs to its session, so that one comes to the front with it.
        _model = new MainModel(profile, new Dialogs(host, () => host.Show(this)), new RecycleBin(), SynchronizationContext.Current!);
        _model.Local.ShowHidden = _model.Remote.ShowHidden = state.ShowHidden;
        DataContext = _model;
        LocalView.Attach(_model, _model.Local);
        RemoteView.Attach(_model, _model.Remote);
        LocalView.LoginRequested += () => _ = host.LoginAsync();
        RemoteView.LoginRequested += () => _ = host.LoginAsync();
        RemoteView.ReconnectRequested += () => _ = _model.ReconnectAsync();
        RemoteView.CancelRequested += () => _ = CancelConnectingAsync();

        bool Folder() => Pane.IsInFolder;
        bool Some() => Folder() && View.Chosen.Count > 0;
        bool Both() => Some() && _model.Local.IsInFolder && _model.Remote.IsInFolder && !_model.IsLost;
        bool Jobs() => this.Jobs.SelectedItems.Count > 0;
        Command login = new("New session", "\uE836", Key.N, ModifierKeys.Control, () => !_model.IsConnecting, host.LoginAsync);
        Command disconnect = new("Disconnect", "\uE8CD", Key.D, ModifierKeys.Control | ModifierKeys.Shift, () => _model.IsConnected, async () => { if (_model.ConfirmLeaving("Disconnect")) await _model.DisconnectAsync(); });
        Command closeTab = new("Close tab", null, Key.W, ModifierKeys.Control, () => true, () => host.CloseTabAsync(this));
        Command refresh = new("Refresh", "\uE72C", Key.R, ModifierKeys.Control, () => Pane.HasSource, async () => await Pane.RefreshAsync());
        Command copy = new("Copy", null, Key.F5, 0, Both, () => { _model.Transfer(Pane, View.Chosen); return Task.CompletedTask; });
        Command edit = new("Edit", "\uE70F", Key.F4, 0, () => Folder() && View.Current is { IsParent: false, Entry.IsDirectory: false } && !(Pane.Side == Side.Remote && _model.IsLost), () => _model.EditAsync(Pane, View.Current!));
        Command editWith = edit with { Label = "Edit with...", Modifiers = ModifierKeys.Shift, Run = () => _model.EditAsync(Pane, View.Current!, choose: true) };
        Command compare = new("Compare", "\uE8A9", Key.F2, ModifierKeys.Shift, () => _model.CanCompare, () => { _model.Compare(); return Task.CompletedTask; });
        Command synchronise = new("Synchronise", "\uE895", Key.S, ModifierKeys.Control, () => _model.CanCompare, () => { _model.Synchronise(); return Task.CompletedTask; });
        Command upload = new("Upload", "\uE898", Key.None, 0, () => LocalView.Chosen.Count > 0 && _model.Local.IsInFolder && _model.Remote.IsInFolder && !_model.IsLost, () => { _model.Transfer(_model.Local, LocalView.Chosen); return Task.CompletedTask; });
        Command download = new("Download", "\uE896", Key.None, 0, () => RemoteView.Chosen.Count > 0 && _model.Local.IsInFolder && !_model.IsLost, () => { _model.Transfer(_model.Remote, RemoteView.Chosen); return Task.CompletedTask; });
        Command move = new("Move", null, Key.F6, 0, Both, () => { _model.Transfer(Pane, View.Chosen, move: true); return Task.CompletedTask; });
        Command moveTo = new("Move to...", null, Key.F6, ModifierKeys.Shift, () => Some() && !(Pane.Side == Side.Remote && _model.IsLost), () => _model.MoveToAsync(Pane, View.Chosen));
        Command newFile = new("New file", null, Key.F7, ModifierKeys.Shift, Folder, () => _model.NewFileAsync(Pane));
        Command select = new("Select by name...", null, Key.Add, 0, () => Pane.HasSource, () => { _model.SelectByName(Pane, add: true); return Task.CompletedTask; });
        Command deselect = new("Deselect by name...", null, Key.Subtract, 0, () => Pane.HasSource, () => { _model.SelectByName(Pane, add: false); return Task.CompletedTask; });
        Command invert = new("Invert selection", null, Key.Multiply, 0, () => Pane.HasSource, () => { MainModel.InvertSelection(Pane); return Task.CompletedTask; });
        Command rename = new("Rename", "\uE8AC", Key.F2, 0, () => Folder() && View.Current is { IsParent: false }, () => _model.RenameAsync(Pane, View.Current!));
        Command folder = new("New folder", "\uE8F4", Key.F7, 0, Folder, () => _model.NewFolderAsync(Pane));
        Command delete = new("Delete", "\uE74D", Key.F8, 0, Some, () => _model.DeleteAsync(Pane, View.Chosen));
        Command properties = new("Properties", "\uE946", Key.F9, 0, Some, () => _model.PropertiesAsync(Pane, View.Chosen));
        Command hidden = new("Hidden files", "\uE7B3", Key.H, ModifierKeys.Control | ModifierKeys.Alt, () => true, () => { _model.Local.ShowHidden = _model.Remote.ShowHidden = !_model.Remote.ShowHidden; UpdateButtons(null, EventArgs.Empty); return Task.CompletedTask; }, () => _model.Remote.ShowHidden);
        Command quit = new("Quit", null, Key.F10, 0, () => true, () => { host.Close(); return Task.CompletedTask; });
        Command pause = new("Pause", "\uE769", Key.None, 0, () => Jobs() && Picked.Any(r => r.Job.State is Core.Transfers.TransferState.Running or Core.Transfers.TransferState.Queued), () => { _model.Transfers.Pause(Picked); return Task.CompletedTask; });
        Command resume = new("Continue", "\uE768", Key.None, 0, () => Jobs() && Picked.Any(r => r.Job.State is Core.Transfers.TransferState.Paused or Core.Transfers.TransferState.Failed or Core.Transfers.TransferState.Cancelled), () => { _model.Transfers.Continue(Picked); return Task.CompletedTask; });
        Command cancel = new("Cancel", "\uE711", Key.None, 0, () => Jobs() && Picked.Any(r => r.Job.State is not (Core.Transfers.TransferState.Done or Core.Transfers.TransferState.Skipped or Core.Transfers.TransferState.Cancelled)), () => { _model.Transfers.Cancel(Picked); return Task.CompletedTask; });
        Command clear = new("Clear finished", "\uEA99", Key.None, 0, () => _model.Transfers.HasFinished, () => { _model.Transfers.ClearFinished(); return Task.CompletedTask; });

        _commands =
        [
            login, disconnect, closeTab, refresh, edit, editWith, compare, synchronise, copy, move, rename, folder, delete, properties, hidden, quit,
            moveTo, newFile, select, deselect, invert,
            // For keyboards without a block of numbers.
            select with { Key = Key.OemPlus, Modifiers = ModifierKeys.Control }, deselect with { Key = Key.OemMinus, Modifiers = ModifierKeys.Control }, invert with { Key = Key.I, Modifiers = ModifierKeys.Control },
            new("Bookmarks", null, Key.B, ModifierKeys.Control, () => Pane.HasSource, () => { View.ShowBookmarks(); return Task.CompletedTask; }),
            delete with { Key = Key.Delete }, properties with { Key = Key.Enter, Modifiers = ModifierKeys.Alt },
            new("Next tab", null, Key.Tab, ModifierKeys.Control, () => true, () => { host.Step(1); return Task.CompletedTask; }),
            new("Previous tab", null, Key.Tab, ModifierKeys.Control | ModifierKeys.Shift, () => true, () => { host.Step(-1); return Task.CompletedTask; }),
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
            new("Stop connecting", null, Key.Escape, 0, () => _model.IsConnecting, CancelConnectingAsync),
            new("Transfers", null, Key.Q, ModifierKeys.Control, () => true, () => { this.Jobs.Focus(); return Task.CompletedTask; }),
            .. new[] { SortColumn.Name, SortColumn.Extension, SortColumn.Modified, SortColumn.Size, SortColumn.Rights }.Select((c, i) =>
                new Command("Sort", null, Key.F3 + i, ModifierKeys.Control, () => true, () => { Pane.Sort(c); return Task.CompletedTask; })),
        ];

        foreach (var group in new Command[][] { [login, disconnect], [refresh], [upload, download], [edit, folder, rename, properties, delete], [compare, synchronise], [hidden] })
        {
            if (Toolbar.Children.Count > 0) Toolbar.Children.Add(new Separator { Style = (Style)FindResource("Gap") });
            foreach (var c in group) Toolbar.Children.Add(Button(c, c == hidden ? null : c.Label, c.Glyph, "Tool"));   // The eye says enough, and so all of them fit in one row.
        }
        foreach (var c in new[] { pause, resume, cancel, clear }) QueueButtons.Children.Add(Button(c, c.Label, c.Glyph, "Queue", new Thickness(7, 3, 7, 3)));
        foreach (var c in new[] { rename, edit, copy, move, folder, delete, properties, quit }) Keys.Children.Add(Button(c, $"{c.Shortcut} {c.Label}", null, "Key", new Thickness(4, 3, 4, 3)));

        LocalView.List.ContextMenu = Menu(edit, editWith, null, upload, move, moveTo, null, folder, newFile, rename, delete, properties, null, select, deselect, invert, null, refresh);
        RemoteView.List.ContextMenu = Menu(edit, editWith, null, download, move, moveTo, null, folder, newFile, rename, delete, properties, null, select, deselect, invert, null, refresh);
        this.Jobs.ContextMenu = Menu(pause, resume, cancel, null, clear);
        this.Jobs.KeyDown += (_, e) => { if (e.Key == Key.Delete) { _model.Transfers.Cancel(Picked); e.Handled = true; } };

        CommandManager.RequerySuggested += _update = UpdateButtons;   // WPF keeps only a weak reference to it.
        _model.PropertyChanged += (_, _) => UpdateButtons(null, EventArgs.Empty);
        _model.Transfers.PropertyChanged += (_, _) => UpdateButtons(null, EventArgs.Empty);
    }

    public MainModel Model => _model;
    private PaneModel Pane => _model.Active;
    private PaneView View => Pane.Side == Side.Local ? LocalView : RemoteView;
    private IEnumerable<TransferRow> Picked => Jobs.SelectedItems.Cast<TransferRow>();

    /// <summary>Shows the folder this PC's side starts in.</summary>
    public async Task StartAsync(string folder)
    {
        if (folder.Length == 0 || !await _model.Local.GoAsync(folder)) await _model.Local.HomeAsync();
    }

    public void FocusActive() => View.FocusList();

    /// <summary>Ends what the closed window or tab no longer needs.</summary>
    public async Task EndAsync()
    {
        CommandManager.RequerySuggested -= _update;
        await _model.DisconnectAsync();
    }

    // ---- commands

    private Button Button(Command c, string? text, string? glyph, string place, Thickness? padding = null)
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
            if (c.IsOn is not null) AutomationProperties.SetItemStatus(b, c.IsOn() ? "on" : "off");   // The style shows it too.
        }
    }

    /// <summary>True when the key was a command here, even one that cannot run now.</summary>
    internal bool Press(Key key, ModifierKeys modifiers)
    {
        bool inList = LocalView.List.IsKeyboardFocusWithin || RemoteView.List.IsKeyboardFocusWithin;
        if (key == Key.Escape && !_model.IsConnecting) return false;
        // Keys that mean something else in a text box, on a button or in the queue act only on the file lists.
        bool everywhere = key is >= Key.F1 and <= Key.F12 or Key.Escape || modifiers.HasFlag(ModifierKeys.Control) && key is Key.N or Key.R or Key.Q or Key.S or Key.L or Key.D or Key.W or Key.Tab || modifiers == (ModifierKeys.Control | ModifierKeys.Alt);
        if (!inList && !(key == Key.Tab && modifiers == 0 && Jobs.IsKeyboardFocusWithin) && !(everywhere && Keyboard.FocusedElement is not TextBox)) return false;
        var command = _commands.FirstOrDefault(c => c.Key == key && c.Modifiers == modifiers);
        if (command is null) return false;
        if (command.Can()) Run(command);
        return true;
    }

    private static async void Run(Command command) => await command.Run();

    private async Task CancelConnectingAsync()
    {
        await _model.CancelConnectingAsync();
        if (_host.Current == this) FocusActive();   // The button that was pressed is gone.
    }

    private void SwitchPane() { if (Pane.Side == Side.Local && _model.Remote.HasSource) RemoteView.FocusList(); else LocalView.FocusList(); }

    public async Task<bool> ConnectAsync((Site Site, string? Secret, bool IsSaved) choice)
    {
        if (!await _model.ConnectAsync(choice.Site, choice.Secret, choice.IsSaved)) return false;
        if (_host.Current == this) RemoteView.FocusList();
        await _model.OfferLeftoversAsync();
        return true;
    }

    private void OnEditState(object? s, System.Windows.Data.DataTransferEventArgs e) => ((TextBlock)s!).Announce();
    private static EditRow Edited(object sender) => (EditRow)((FrameworkElement)sender).DataContext;
    private void OnEditAgain(object s, RoutedEventArgs e) => _model.Edits.OpenAgain(Edited(s));
    private void OnEditSend(object s, RoutedEventArgs e) => _model.Edits.SendAgain(Edited(s));
    private void OnEditStop(object s, RoutedEventArgs e) => _model.Edits.Stop(Edited(s));

    private void OnJobsSize(object s, SizeChangedEventArgs e)
    {
        double others = ((GridView)Jobs.View).Columns.Where(c => c != TargetColumn).Sum(c => c.ActualWidth > 0 ? c.ActualWidth : c.Width);
        TargetColumn.Width = Math.Max(120, Jobs.ActualWidth - others - SystemParameters.VerticalScrollBarWidth - 6);
    }
}
