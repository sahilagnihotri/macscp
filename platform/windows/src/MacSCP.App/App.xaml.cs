using System.Windows;
using MacSCP.App.Models;
using MacSCP.App.Shell;
using MacSCP.App.Views;
using Microsoft.Win32;

namespace MacSCP.App;

public partial class App : Application
{
    /// <summary>For tests, which need the resources but must never open the profile of this PC.</summary>
    internal bool OnlyResources { get; init; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (OnlyResources) return;
        string? folder = null;
        for (int i = 0; i < e.Args.Length; i++)
            if (e.Args[i] == "--profile" && i + 1 < e.Args.Length) folder = e.Args[++i];
            else if (e.Args[i] == "--dark") _forced = "Dark";   // To look at the dark colours without changing Windows.
        if (_forced is not null) ThemeMode = ThemeMode.Dark;

        ApplyColours();
        SystemEvents.UserPreferenceChanged += (_, _) => Dispatcher.BeginInvoke(ApplyColours);
        // One broken action must not take running transfers down with it.
        DispatcherUnhandledException += (_, x) =>
        {
            x.Handled = true;
            Console.Error.WriteLine(x.Exception);
            var window = Windows.OfType<MainWindow>().FirstOrDefault(w => w.IsVisible);
            // Without a window there is nothing to go on with, and an error while showing an error must not go round in circles.
            if (_showing || window is null)
            {
                MessageBox.Show(x.Exception.Message, "MacSCP has to close", MessageBoxButton.OK, MessageBoxImage.Error);
                Environment.Exit(1);
            }
            _showing = true;
            try { Dialogs.ShowError(window, "Something went wrong", $"{x.Exception.Message}\n\nThe app goes on. If it behaves oddly, restart it."); }
            finally { _showing = false; }
        };
        new MainWindow(new Profile(folder)).Show();
    }

    private bool _showing;
    private string? _forced;
    private string _colours = "Light";

    private void ApplyColours()
    {
        const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        var wanted = _forced ?? (SystemParameters.HighContrast ? "Contrast" : Registry.GetValue(key, "AppsUseLightTheme", 1) is 0 ? "Dark" : "Light");
        if (wanted == _colours) return;
        _colours = wanted;
        var all = Resources.MergedDictionaries;
        for (int i = 0; i < all.Count; i++)
            // The whole name: WPF's own theme is called Fluent.Light.xaml.
            if (all[i].Source?.OriginalString is { } s && (s.EndsWith("Themes/Light.xaml") || s.EndsWith("Themes/Dark.xaml") || s.EndsWith("Themes/Contrast.xaml")))
                all[i] = new ResourceDictionary { Source = new($"pack://application:,,,/MacSCP;component/Themes/{wanted}.xaml") };
    }
}
