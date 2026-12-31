using System.IO;
using System.Windows;
using System.Windows.Input;
using MacSCP.App.Models;
using MacSCP.Core.Sites;
using Microsoft.Win32;

namespace MacSCP.App.Views;

public partial class LoginWindow : Window
{
    private readonly LoginModel _model;

    public (Site Site, string? Secret, bool IsSaved)? Choice { get; private set; }

    public LoginWindow(LoginModel model)
    {
        InitializeComponent();
        DataContext = _model = model;
        model.PropertyChanged += (_, e) =>
        {
            // A PasswordBox cannot be bound, on purpose.
            if (e.PropertyName == nameof(LoginModel.Secret) && SecretBox.Password != model.Secret) SecretBox.Password = model.Secret;
            ShowState();
            if (e.PropertyName == nameof(LoginModel.Problem)) ProblemText.Announce();
        };
        ShowState();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !AuthBox.IsDropDownOpen) Close(); };
        Loaded += (_, _) => { if (model.HasSites) Sites.Focus(); else HostBox.Focus(); };
    }

    private void ShowState()
    {
        NoticeBar.Visibility = _model.Notice is null ? Visibility.Collapsed : Visibility.Visible;
        NoSites.Visibility = _model.HasSites ? Visibility.Collapsed : Visibility.Visible;
        DeleteButton.IsEnabled = _model.IsSaved;
    }

    private void OnSite(object s, RoutedPropertyChangedEventArgs<object> e) => _model.Choose(e.NewValue as SiteNode);
    private void OnSiteDoubleClick(object s, MouseButtonEventArgs e) { if (Sites.SelectedItem is SiteNode { IsFolder: false } && e.OriginalSource is not System.Windows.Shapes.Path) OnLogin(s, e); }
    private void OnSecret(object s, RoutedEventArgs e) => _model.Secret = SecretBox.Password;
    private void OnNew(object s, RoutedEventArgs e) { _model.New(); HostBox.Focus(); }
    private void OnDelete(object s, RoutedEventArgs e) => _model.Delete();
    private void OnSave(object s, RoutedEventArgs e) => _model.Save();

    private void OnImport(object s, RoutedEventArgs e)
    {
        if (File.Exists(SshConfigImporter.DefaultPath)) { _model.Import(SshConfigImporter.DefaultPath); return; }
        var pick = new OpenFileDialog { Title = "Choose an OpenSSH config file", Filter = "All files|*.*" };
        if (pick.ShowDialog(this) == true) _model.Import(pick.FileName);
    }

    private void OnBrowse(object s, RoutedEventArgs e)
    {
        var keys = Path.GetDirectoryName(SshConfigImporter.DefaultPath)!;
        var pick = new OpenFileDialog { Title = "Choose a private key", Filter = "All files|*.*", InitialDirectory = Directory.Exists(keys) ? keys : "" };
        if (pick.ShowDialog(this) == true) _model.KeyPath = pick.FileName;
    }

    private void OnLogin(object s, RoutedEventArgs e)
    {
        if (_model.Login() is not { } choice) return;
        Choice = choice;
        DialogResult = true;
    }
}
