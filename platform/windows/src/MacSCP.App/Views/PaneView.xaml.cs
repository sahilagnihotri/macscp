using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MacSCP.App.Models;
using MacSCP.Core.Files;

namespace MacSCP.App.Views;

/// <summary>Shows one <see cref="PaneModel"/>. Turns mouse and list events into calls on the model.</summary>
public partial class PaneView : UserControl
{
    private const string Dragged = "MacSCP.Pane";
    private MainModel _main = null!;
    private PaneModel _pane = null!;
    private Point? _pressedAt;
    private Row? _pressedOnSelected;
    private ListViewItem? _dropRow;
    private (string Path, string Name, int Index) _cursor;
    private (string Path, SortColumn By, bool Descending) _shown;

    public event Action? LoginRequested, ReconnectRequested, CancelRequested;

    public PaneView() => InitializeComponent();

    public void Attach(MainModel main, PaneModel pane)
    {
        (_main, _pane, DataContext) = (main, pane, pane);
        bool local = pane.Side == Side.Local;
        System.Windows.Automation.AutomationProperties.SetAutomationId(List, pane.Side + "List");
        System.Windows.Automation.AutomationProperties.SetName(List, local ? "Files on this PC" : "Files on the server");
        System.Windows.Automation.AutomationProperties.SetAutomationId(PathBox, pane.Side + "Path");
        System.Windows.Automation.AutomationProperties.SetAutomationId(StatusText, pane.Side + "Status");
        System.Windows.Automation.AutomationProperties.SetAutomationId(ErrorText, pane.Side + "Error");
        if (local) ((GridView)List.View).Columns.Remove(RightsColumn); else DrivesButton.Visibility = Visibility.Collapsed;
        List.ItemContainerStyle = new Style(typeof(ListViewItem), List.ItemContainerStyle) { Setters = { new Setter(TagProperty, new DynamicResourceExtension(local ? "HereTint" : "ThereTint")) } };
        pane.SelectRequested += SelectNames;
        pane.PropertyChanged += (_, e) => { ShowState(); if (e.PropertyName == nameof(PaneModel.Error)) ErrorText.Announce(); };
        main.PropertyChanged += (_, _) => ShowState();
        ShowState();
    }

    private void ShowState()
    {
        Bar.SetResourceReference(Border.BackgroundProperty, !_pane.IsActive ? "Idle" : _pane.Side == Side.Local ? "Here" : "There");
        SetResourceReference(ForegroundProperty, _pane.IsActive ? "BarInk" : "IdleInk");
        bool connecting = _pane.Side == Side.Remote && _main.IsConnecting, lost = _pane.Side == Side.Remote && _main.IsLost && !connecting;
        ErrorBar.Visibility = _pane.Error is null ? Visibility.Collapsed : Visibility.Visible;
        ReconnectButton.Visibility = lost ? Visibility.Visible : Visibility.Collapsed;
        Busy.Visibility = _pane.IsBusy || connecting ? Visibility.Visible : Visibility.Collapsed;
        Empty.Visibility = _pane.HasSource || connecting ? Visibility.Collapsed : Visibility.Visible;
        Connecting.Visibility = connecting ? Visibility.Visible : Visibility.Collapsed;
        var to = connecting ? $"Connecting to {_main.ConnectingTo}" : "";
        if (ConnectingText.Text != to) { ConnectingText.Text = to; if (connecting) ConnectingText.Announce(); }
        var said = connecting ? _main.ServerText ?? "" : "";
        if (ServerText.Text != said)
        {
            ServerText.Text = said;
            ServerSays.Visibility = said.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            ServerSaysText.Text = said.Length > 0 ? "The server says this, and may be waiting for you:" : "";
            ServerSaysText.Announce();
        }
        List.Visibility = _pane.HasSource ? Visibility.Visible : Visibility.Hidden;
        LoginButton.IsEnabled = !_main.IsConnecting;
        BackButton.IsEnabled = _pane.CanGoBack;
        ForwardButton.IsEnabled = _pane.CanGoForward;
        foreach (var head in ((GridView)List.View).Columns.Select(c => (GridViewColumnHeader)c.Header))
        {
            var column = Enum.Parse<SortColumn>((string)head.Tag);
            head.Content = head.Tag + (column != _pane.SortBy ? "" : _pane.Descending ? " \u25BE" : " \u25B4");
        }
    }

    // ---- selection and focus

    private void OnSelection(object s, SelectionChangedEventArgs e) => _pane.Select(List.SelectedItems.Cast<Row>());
    private void OnListFocus(object s, KeyboardFocusChangedEventArgs e)
    {
        _main.Active = _pane;
        if (e.NewFocus is ListViewItem { Content: Row row }) _cursor = (_pane.Path, row.Name, List.Items.IndexOf(row));
    }
    // A row that is clicked takes the keyboard itself. Nothing may scroll before that, or the click lands on another row.
    private void OnListMouseDown(object s, MouseButtonEventArgs e)
    {
        _main.Active = _pane;
        if (!List.IsKeyboardFocusWithin && RowAt(e.OriginalSource) is null) List.Focus();
    }

    /// <summary>The row with the cursor, which is not always a selected one.</summary>
    public Row? Current => Keyboard.FocusedElement is ListViewItem { Content: Row row } item && ItemsControl.ItemsControlFromItemContainer(item) == List ? row : List.SelectedItem as Row;

    /// <summary>What a command acts on: the selected rows, or the one with the cursor when none is selected. Never "..".</summary>
    public IReadOnlyList<Row> Chosen => _pane.Selected.Count > 0 ? _pane.Selected : Current is { IsParent: false } row ? [row] : [];

    public void FocusList()
    {
        _main.Active = _pane;
        FocusRow(List.SelectedItem as Row ?? (List.Items.Count > 0 ? (Row)List.Items[0] : null));
    }

    private void FocusRow(Row? row)
    {
        if (row is null) { List.Focus(); return; }
        List.ScrollIntoView(row);
        List.UpdateLayout();
        if (List.ItemContainerGenerator.ContainerFromItem(row) is ListViewItem item) item.Focus(); else List.Focus();
    }

    private void SelectNames(IReadOnlyCollection<string> names, bool keepCursor)
    {
        bool focused = List.IsKeyboardFocusWithin || _main.Active == _pane && !IsTextFocused();
        // The same list again, after a transfer for example. Someone who looks at another part of it than the cursor stays there.
        var showing = (_pane.Path, _pane.SortBy, _pane.Descending);
        double? stay = keepCursor && _shown == showing && Scroll is { } scroll && !(_cursor.Path == _pane.Path && _cursor.Index >= scroll.VerticalOffset && _cursor.Index < scroll.VerticalOffset + scroll.ViewportHeight)
            ? scroll.VerticalOffset : null;   // In rows, and still that of the old list.
        _shown = showing;
        var wanted = names.ToHashSet();
        var rows = _pane.Rows.Where(r => wanted.Contains(r.Name)).ToList();
        List.SelectOnly(rows);
        Row? target = null;
        if (keepCursor && _cursor.Path == _pane.Path && _pane.Rows.Count > 0)   // A deleted row leaves the cursor to the one that took its place.
            target = _pane.Rows.FirstOrDefault(r => r.Name == _cursor.Name) ?? _pane.Rows[Math.Clamp(_cursor.Index, 0, _pane.Rows.Count - 1)];
        target ??= rows.FirstOrDefault() ?? _pane.Rows.FirstOrDefault();
        if (target is null) return;
        if (focused && Window.GetWindow(this)?.IsActive == true) FocusRow(target); else if (stay is null) List.ScrollIntoView(target);
        if (stay is { } offset) Scroll?.ScrollToVerticalOffset(offset);
    }

    private ScrollViewer? Scroll => Find(List);
    private static ScrollViewer? Find(DependencyObject o)
    {
        if (o is ScrollViewer s) return s;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) if (Find(VisualTreeHelper.GetChild(o, i)) is { } found) return found;
        return null;
    }

    private static bool IsTextFocused() => Keyboard.FocusedElement is TextBox;

    public void SelectAll() { List.SelectAll(); if (_pane.Rows.FirstOrDefault() is { IsParent: true } up) List.SelectedItems.Remove(up); }

    /// <summary>Ins: marks the row and goes to the next, as in WinSCP.</summary>
    public void MarkAndMoveOn()
    {
        if (Current is not { } row) return;
        int i = List.Items.IndexOf(row);
        if (!row.IsParent) { if (List.SelectedItems.Contains(row)) List.SelectedItems.Remove(row); else List.SelectedItems.Add(row); }
        if (i + 1 < List.Items.Count) FocusRow((Row)List.Items[i + 1]);
    }

    public void FocusPath() { PathBox.Focus(); PathBox.SelectAll(); }

    public async Task OpenAsync(Row row) { if (!await _pane.OpenAsync(row)) _main.Transfer(_pane, [row]); }

    private async void OnRowDoubleClick(object s, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && s is ListViewItem { Content: Row row }) { e.Handled = true; await OpenAsync(row); }
    }

    // ---- the bar

    private async void OnBack(object s, RoutedEventArgs e) => await _pane.BackAsync();
    private async void OnForward(object s, RoutedEventArgs e) => await _pane.ForwardAsync();
    private async void OnUp(object s, RoutedEventArgs e) => await _pane.UpAsync();
    private async void OnHome(object s, RoutedEventArgs e) => await _pane.HomeAsync();
    private async void OnDrives(object s, RoutedEventArgs e) => await _pane.GoAsync(LocalSource.Drives);
    private void OnBookmarks(object s, RoutedEventArgs e) => ShowBookmarks();

    /// <summary>The remembered folders of this side, and an entry that remembers or forgets the one on screen.</summary>
    public void ShowBookmarks()
    {
        if (!_pane.HasSource) return;
        var known = _main.BookmarksOf(_pane);
        var menu = new ContextMenu { PlacementTarget = BookmarksButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var toggle = new MenuItem { Header = known.Contains(_pane.Path) ? "Forget this folder" : "Remember this folder", IsEnabled = _pane.IsInFolder };
        toggle.Click += (_, _) => _main.ToggleBookmark(_pane);
        menu.Items.Add(toggle);
        if (known.Count > 0) menu.Items.Add(new Separator());
        foreach (var folder in known)
        {
            var item = new MenuItem { Header = new TextBlock { Text = folder } };   // As plain text an underscore would become a shortcut.
            AutomationProperties.SetName(item, folder);
            item.Click += async (_, _) => { if (await _pane.GoAsync(folder)) FocusList(); };
            menu.Items.Add(item);
        }
        BookmarksButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void OnCloseError(object s, RoutedEventArgs e) => _pane.Error = null;
    private void OnLogin(object s, RoutedEventArgs e) => LoginRequested?.Invoke();
    private void OnReconnect(object s, RoutedEventArgs e) => ReconnectRequested?.Invoke();
    // The window leaves Esc to a text box, but this one has no use for it.
    private void OnServerTextKey(object s, KeyEventArgs e) { if (e.Key == Key.Escape) { e.Handled = true; OnCancelConnecting(s, e); } }
    private void OnCancelConnecting(object s, RoutedEventArgs e) => CancelRequested?.Invoke();
    private void OnHead(object s, RoutedEventArgs e) { if (e.OriginalSource is GridViewColumnHeader { Tag: string tag }) _pane.Sort(Enum.Parse<SortColumn>(tag)); }

    private async void OnPathKey(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { FocusList(); e.Handled = true; }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (await _pane.GoToTypedAsync(PathBox.Text)) FocusList();
    }

    /// <summary>What was typed and not opened is not where the pane is.</summary>
    private void OnPathLeft(object s, KeyboardFocusChangedEventArgs e) => PathBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();

    // The name takes the room the other columns leave.
    private void OnListSize(object s, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        double others = ((GridView)List.View).Columns.Where(c => c != NameColumn).Sum(c => c.ActualWidth > 0 ? c.ActualWidth : c.Width);
        NameColumn.Width = Math.Max(120, List.ActualWidth - others - SystemParameters.VerticalScrollBarWidth - 6);
    }

    // ---- drag and drop

    private void OnPress(object s, MouseButtonEventArgs e)
    {
        (_pressedAt, _pressedOnSelected) = (null, null);
        if (RowAt(e.OriginalSource) is not { Content: Row { IsParent: false } row } item) return;
        _pressedAt = e.GetPosition(List);
        // Pressing on one of several selected rows may start a drag of all of them. The list would drop the others.
        if (item.IsSelected && List.SelectedItems.Count > 1 && Keyboard.Modifiers == ModifierKeys.None && e.ClickCount == 1)
        {
            _pressedOnSelected = row;
            item.Focus();
            e.Handled = true;
        }
    }

    private void OnRelease(object s, MouseButtonEventArgs e)
    {
        if (_pressedOnSelected is { } row) List.SelectedItem = row;
        (_pressedAt, _pressedOnSelected) = (null, null);
    }

    private void OnMouseMoved(object s, MouseEventArgs e)
    {
        if (_pressedAt is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var moved = e.GetPosition(List) - start;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        (_pressedAt, _pressedOnSelected) = (null, null);
        StartDrag();
    }

    /// <summary>Returns when the mouse button is released.</summary>
    internal void StartDrag()
    {
        if (_pane.Selected.Count == 0 || !_pane.IsInFolder) return;
        if (_pane.Side == Side.Remote) { if (_main.Offer(_pane.Selected) is { } files) Shell.VirtualFiles.Drag(files, _pane); return; }
        var data = new DataObject(Dragged, _pane);
        data.SetData(DataFormats.FileDrop, _pane.Selected.Select(r => _pane.Source!.Join(_pane.Path, r.Name)).ToArray());
        DragDrop.DoDragDrop(List, data, DragDropEffects.Copy);
    }

    private static ListViewItem? RowAt(object source)
    {
        for (var d = source as DependencyObject; d is not null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ListViewItem item) return item;
        return null;
    }

    private bool Accepts(DragEventArgs e) =>
        _pane.IsInFolder && (IsNeighbour(e, out var from) || from != _pane && e.Data.GetDataPresent(DataFormats.FileDrop));

    /// <summary>From the other pane of this window. Files from the PC side of another window come in as files from Explorer do.</summary>
    private bool IsNeighbour(DragEventArgs e, out PaneModel from) => (from = (e.Data.GetData(Dragged) as PaneModel ?? Shell.VirtualFiles.From)!) is not null && from == _main.Other(_pane);

    private void OnDragOver(object s, DragEventArgs e)
    {
        e.Handled = true;
        bool yes = Accepts(e);
        e.Effects = yes ? DragDropEffects.Copy : DragDropEffects.None;
        MarkDrop(yes ? FolderAt(e) : null);
    }

    private static ListViewItem? FolderAt(DragEventArgs e) => RowAt(e.OriginalSource) is { Content: Row { Entry.IsDirectory: true } } row ? row : null;

    private void OnDragLeave(object s, DragEventArgs e) => MarkDrop(null);

    /// <summary>The style draws a frame around the row that would take the files.</summary>
    public static readonly DependencyProperty IsDropTargetProperty = DependencyProperty.RegisterAttached("IsDropTarget", typeof(bool), typeof(PaneView));
    public static bool GetIsDropTarget(DependencyObject o) => (bool)o.GetValue(IsDropTargetProperty);
    public static void SetIsDropTarget(DependencyObject o, bool value) => o.SetValue(IsDropTargetProperty, value);

    private void MarkDrop(ListViewItem? row)
    {
        if (_dropRow == row) return;
        _dropRow?.ClearValue(IsDropTargetProperty);
        _dropRow = row;
        row?.SetValue(IsDropTargetProperty, true);
    }

    private void OnDrop(object s, DragEventArgs e)
    {
        e.Handled = true;
        // Not the marked row: a drop can come without a move over the list before it.
        var folder = FolderAt(e)?.Content is Row r ? r.IsParent ? _pane.Source!.Parent(_pane.Path) : _pane.Source!.Join(_pane.Path, r.Name) : null;
        MarkDrop(null);
        if (!Accepts(e)) return;
        if (IsNeighbour(e, out var from)) _main.Transfer(from, from.Selected, folder);
        else if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        else if (_pane.Side == Side.Remote) _main.Upload(paths, folder);
        else _ = _main.CopyHereAsync(paths, folder, Window.GetWindow(this) is { } w ? new System.Windows.Interop.WindowInteropHelper(w).Handle : 0);
    }
}
