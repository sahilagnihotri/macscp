using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MacSCP.App.Models;
using MacSCP.Core.Sites;

namespace MacSCP.App.Views;

/// <summary>The window: a row of tabs, each with a session of its own. Those in the background go on with their transfers.</summary>
public partial class MainWindow : Window
{
    private readonly Profile _profile;
    private readonly List<Task> _ending = [];
    private bool _leaving;

    public MainWindow(Profile profile, bool askLogin = true)
    {
        InitializeComponent();
        _profile = profile;
        var state = profile.LoadState();
        Restore(state);
        var first = Add(state);
        PreviewKeyDown += (_, e) => e.Handled = Current.Press(e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers);
        Loaded += async (_, _) =>
        {
            await first.StartAsync(state.LocalFolder);
            first.FocusActive();
            if (!askLogin) return;
            await first.Model.AskAboutLeftoversAsync();
            if (IsVisible) await LoginAsync();   // The window may have been closed meanwhile.
        };
    }

    // ---- tabs

    internal IReadOnlyList<SessionView> Sessions => [.. Tabs.Items.Cast<TabItem>().Select(View)];
    internal SessionView Current => View((TabItem)Tabs.SelectedItem);
    private static SessionView View(TabItem tab) => (SessionView)tab.Tag;
    private TabItem Tab(SessionView view) => Tabs.Items.Cast<TabItem>().Single(t => t.Tag == view);

    private SessionView Add(AppState state)
    {
        var view = new SessionView(this, _profile, state) { Visibility = Visibility.Collapsed };
        Host.Children.Add(view);
        var tab = new TabItem { Tag = view, DataContext = view.Model };
        tab.PreviewMouseDown += async (_, e) => { if (e.ChangedButton == MouseButton.Middle) { e.Handled = true; await CloseTabAsync(view); } };
        tab.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler(async (_, e) => { e.Handled = true; await CloseTabAsync(view); }));
        view.Model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainModel.WindowTitle) && view == Current) Title = view.Model.WindowTitle; };
        Tabs.Items.Add(tab);
        if (Tabs.SelectedItem is null) Tabs.SelectedItem = tab;
        ShowStrip();
        return view;
    }

    private void ShowStrip() => Tabs.Visibility = Tabs.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

    private void OnTab(object s, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Tabs || Tabs.SelectedItem is not TabItem) return;
        foreach (SessionView v in Host.Children) v.Visibility = v == Current ? Visibility.Visible : Visibility.Collapsed;
        Title = Current.Model.WindowTitle;
        if (e.RemovedItems.Count == 0) return;   // The first tab of a window that opens.
        // Once it can be seen. A hidden list cannot take the keyboard.
        var now = Current;
        Dispatcher.BeginInvoke(() => { if (Tabs.SelectedItem is TabItem && now == Current && IsActive) now.FocusActive(); }, System.Windows.Threading.DispatcherPriority.Input);
    }

    internal void Show(SessionView view) { if (Host.Children.Contains(view)) Tabs.SelectedItem = Tab(view); }

    internal void Step(int by) => Tabs.SelectedIndex = (Tabs.SelectedIndex + by + Tabs.Items.Count) % Tabs.Items.Count;

    /// <summary>The last tab stays, without a server.</summary>
    internal async Task CloseTabAsync(SessionView view)
    {
        if (!Host.Children.Contains(view)) return;
        if (!view.Model.ConfirmLeaving(Tabs.Items.Count == 1 ? "Disconnect" : "Close tab") || !Host.Children.Contains(view)) return;
        if (Tabs.Items.Count == 1) { await view.Model.DisconnectAsync(); return; }   // Counted again: the others can have gone while the question was open.
        Remove(view);
        var ending = view.EndAsync();
        _ending.Add(ending);
        try { await ending; } finally { _ending.Remove(ending); }
    }

    private void Remove(SessionView view)
    {
        var tab = Tab(view);
        if (Tabs.SelectedItem == tab) Tabs.SelectedIndex = Tabs.SelectedIndex == Tabs.Items.Count - 1 ? Tabs.SelectedIndex - 1 : Tabs.SelectedIndex + 1;
        Tabs.Items.Remove(tab);
        Host.Children.Remove(view);
        ShowStrip();
    }

    internal async Task LoginAsync()
    {
        var model = new LoginModel(_profile.Sites, new Dialogs(this));
        var window = new LoginWindow(model) { Owner = this };
        if (window.ShowDialog() != true || window.Choice is not { } choice) return;
        // One tab is one server, so the next server gets its own.
        var from = Current;
        if (!from.Model.IsConnected && !from.Model.IsConnecting) { await from.ConnectAsync(choice); return; }
        var view = Add(new() { ShowHidden = from.Model.Remote.ShowHidden });
        Show(view);
        await view.StartAsync(from.Model.Local.Path);
        if (!await view.ConnectAsync(choice) && Host.Children.Contains(view) && !view.Model.IsConnected && Tabs.Items.Count > 1)
        {
            Remove(view);
            await view.EndAsync();
            Show(from);
        }
    }

    // ---- window

    private void Restore(AppState state)
    {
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
        if (!MainModel.ConfirmLeaving(Sessions.Select(v => v.Model), new Dialogs(this), "Quit")) return;
        _leaving = true;
        var r = RestoreBounds;
        var shown = Current.Model;
        _profile.SaveState(_profile.LoadState() with { Left = r.Left, Top = r.Top, Width = r.Width, Height = r.Height, Maximized = WindowState == WindowState.Maximized, ShowHidden = shown.Local.ShowHidden, LocalFolder = shown.Local.Path });
        Hide();
        var models = Sessions.Select(v => v.Model).ToList();
        foreach (var m in models) m.IsQuitting = true;
        // Part files are closed properly before the process ends. A server that no longer answers must not keep it alive.
        await Task.WhenAny(Task.WhenAll([.. Sessions.Select(v => v.EndAsync()), .. _ending]), Task.Delay(TimeSpan.FromSeconds(8)));
        MainModel.TellLostLists(models, new Dialogs(this));
        Close();
    }
}
