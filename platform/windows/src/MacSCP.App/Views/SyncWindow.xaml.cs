using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MacSCP.App.Models;

namespace MacSCP.App.Views;

public partial class SyncWindow : Window
{
    private readonly SyncModel _model;
    private bool _closing;

    public SyncWindow(SyncModel model)
    {
        InitializeComponent();
        DataContext = _model = model;
        model.PropertyChanged += (_, e) =>
        {
            ShowState();
            // Not each folder that is read, only what came of it.
            if (e.PropertyName == nameof(SyncModel.Problem)) ProblemText.Announce();
            if (e.PropertyName == nameof(SyncModel.Status) && !model.IsBusy) StatusText.Announce();
        };
        ShowState();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !DirectionBox.IsDropDownOpen) { e.Handled = true; OnClose(this, e); } };
        Loaded += (_, _) => CompareButton.Focus();
    }

    private void ShowState()
    {
        ProblemText.Visibility = _model.Problem is null ? Visibility.Collapsed : Visibility.Visible;
        Hint.Visibility = _model.IsCompared || _model.IsBusy ? Visibility.Collapsed : Visibility.Visible;
        Options.IsEnabled = !_model.IsBusy;
        CompareButton.IsEnabled = !_model.IsBusy;
        CloseButton.Content = _model.IsBusy ? "Stop" : "Close";
        // The next step is the coloured one.
        CompareButton.IsDefault = !_model.CanRun;
        CompareButton.SetResourceReference(StyleProperty, _model.CanRun ? typeof(Button) : "AccentButtonStyle");
        RunButton.SetResourceReference(StyleProperty, _model.CanRun ? "AccentButtonStyle" : typeof(Button));
    }

    private async void OnCompare(object s, RoutedEventArgs e)
    {
        await _model.CompareAsync();
        if (_model.Rows.Count == 0 || !IsVisible) return;
        List.SelectedIndex = 0;
        List.UpdateLayout();
        (List.ItemContainerGenerator.ContainerFromIndex(0) as UIElement ?? List).Focus();
    }

    private async void OnRun(object s, RoutedEventArgs e) { if (await _model.RunAsync() && IsVisible) { _closing = true; Close(); } }
    private void OnClose(object s, RoutedEventArgs e) { if (_model.IsBusy) _model.Stop(); else Close(); }
    private void OnAll(object s, RoutedEventArgs e) { _model.Tick(_model.Rows, _model.AllTicked != true); AllBox.GetBindingExpression(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty)?.UpdateTarget(); }

    private void OnListKey(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Space) return;
        e.Handled = true;
        var rows = List.SelectedItems.Cast<SyncRow>().Where(r => r.CanTick).ToList();
        _model.Tick(rows, !rows.TrueForAll(r => r.IsTicked));
    }

    private void OnListSize(object s, SizeChangedEventArgs e)
    {
        double others = ((GridView)List.View).Columns.Where(c => c != PathColumn).Sum(c => c.ActualWidth > 0 ? c.ActualWidth : c.Width);
        PathColumn.Width = Math.Max(140, List.ActualWidth - others - SystemParameters.VerticalScrollBarWidth - 6);
    }

    // The X in the corner stops the work first. A deletion that has begun is not left alone without anyone to tell.
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closing || !_model.IsBusy) return;
        _model.Stop();
        e.Cancel = true;
    }
}
