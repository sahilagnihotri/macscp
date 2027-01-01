using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MacSCP.App.Models;
using MacSCP.Core.Editing;
using MacSCP.Core.Sftp;
using MacSCP.Core.Sites;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Views;

/// <summary>All small dialogs. They share one shape: a question, what follows from the answer, and buttons that say what they do.</summary>
/// <param name="come">Brings the session that asks to the front.</param>
public sealed partial class Dialogs(Window owner, Action? come = null) : IDialogs
{
    private sealed class Box : Window
    {
        private readonly StackPanel _answers;
        public StackPanel Body { get; } = new() { Margin = new(22, 20, 22, 18), MinWidth = 340 };

        public Box(Window? owner, string title, string question, string? text)
        {
            Style = (Style)Application.Current.FindResource("Dialog");
            Title = title;
            Owner = owner is { IsVisible: true } ? owner : null;
            WindowStartupLocation = Owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
            Body.Children.Add(new TextBlock { Text = question, Style = (Style)FindResource("Title") });
            if (text is not null) Say(text);
            _answers = new() { Style = (Style)FindResource("Answers") };
            Content = Body;
            AutomationProperties.SetAutomationId(this, "Dialog");
        }

        public void Say(string text) => Body.Children.Add(new TextBlock { Text = text, Style = (Style)FindResource("Said") });

        public Button Answer(string text, Action? act, bool isDefault = false, bool isCancel = false)
        {
            var b = new Button { Content = text, MinWidth = 88, Margin = new(8, 0, 0, 0), IsDefault = isDefault, IsCancel = isCancel };
            if (isDefault) b.SetResourceReference(StyleProperty, "AccentButtonStyle");
            AutomationProperties.SetAutomationId(b, "Answer" + text.Replace(" ", ""));
            b.Click += (_, _) => act?.Invoke();
            _answers.Children.Add(b);
            return b;
        }

        public bool Ask()
        {
            Body.Children.Add(_answers);
            return ShowDialog() == true;
        }

        public Grid Table()
        {
            var g = new Grid { Margin = new(0, 14, 0, 0) };
            g.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new());
            Body.Children.Add(g);
            return g;
        }

        public void Line(Grid g, string label, UIElement value)
        {
            var name = new TextBlock { Text = label, Style = (Style)FindResource("Label"), Margin = new(0, 3, 18, 3) };
            Grid.SetRow(name, g.RowDefinitions.Count); Grid.SetRow(value, g.RowDefinitions.Count); Grid.SetColumn(value, 1);
            g.RowDefinitions.Add(new() { Height = GridLength.Auto });
            g.Children.Add(name); g.Children.Add(value);
        }

        public void Line(Grid g, string label, string value) => Line(g, label, new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, MaxWidth = 360, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 3, 0, 3) });
    }

    public bool Confirm(string title, string text, string action, bool danger = false)
    {
        var box = new Box(owner, "MacSCP", title, text);
        // Where something is lost, Enter must not be enough by accident: the safe answer has the focus.
        box.Answer(action, () => box.DialogResult = true, isDefault: !danger);
        var no = box.Answer("Cancel", null, isCancel: true);
        if (danger) box.Loaded += (_, _) => no.Focus();
        return box.Ask();
    }

    public string? AskText(string title, string label, string initial, string action, Func<string, string?> problem)
    {
        var box = new Box(owner, "MacSCP", title, null);
        box.Say(label);
        var input = new TextBox { Text = initial, Margin = new(0, 6, 0, 0), MinWidth = 360 };
        AutomationProperties.SetAutomationId(input, "Text"); AutomationProperties.SetName(input, label);
        var why = new TextBlock { Style = (Style)box.FindResource("Said"), Margin = new(0, 6, 0, 0), MinHeight = 19 };
        why.SetResourceReference(TextBlock.ForegroundProperty, "Alarm");
        AutomationProperties.SetLiveSetting(why, AutomationLiveSetting.Polite);
        box.Body.Children.Add(input); box.Body.Children.Add(why);
        var yes = box.Answer(action, () => box.DialogResult = true, isDefault: true);
        box.Answer("Cancel", null, isCancel: true);
        void Check()
        {
            var p = input.Text.Length == 0 ? "" : problem(input.Text);
            var before = why.Text;
            why.Text = string.IsNullOrEmpty(p) ? "" : char.ToUpper(p[0]) + p[1..] + ".";
            if (why.Text != before) why.Announce();
            yes.IsEnabled = p is null;
        }
        input.TextChanged += (_, _) => Check();
        Check();
        // Only the name without its ending is selected, because that is what people change.
        int dot = initial.LastIndexOf('.');
        box.Loaded += (_, _) => { input.Focus(); input.Select(0, dot > 0 ? dot : initial.Length); };
        return box.Ask() ? input.Text : null;
    }

    public (string Secret, bool Save)? AskSecret(Site site, string? reason, bool canSave)
    {
        bool key = site.Auth == SiteAuth.KeyFile;
        var box = new Box(owner, "Log in", key ? "Passphrase of the key" : $"Password for {site.Username}@{site.Host}", reason);
        if (key) box.Say(site.KeyPath ?? "");
        var input = new PasswordBox { Margin = new(0, 12, 0, 0), MinWidth = 340 };
        AutomationProperties.SetAutomationId(input, "AskSecret"); AutomationProperties.SetName(input, key ? "Passphrase" : "Password");
        var save = new CheckBox { Content = "Save it in Windows Credential Manager", Margin = new(0, 10, 0, 0), Visibility = canSave ? Visibility.Visible : Visibility.Collapsed };
        box.Body.Children.Add(input); box.Body.Children.Add(save);
        box.Answer("Log in", () => box.DialogResult = true, isDefault: true);
        box.Answer("Cancel", null, isCancel: true);
        box.Loaded += (_, _) => input.Focus();
        return box.Ask() ? (input.Password, save.IsChecked == true) : null;
    }

    public (string Program, bool Remember)? AskEditor(string file, IReadOnlyList<Editor> found, string? usual, bool remember)
    {
        var box = new Box(owner, "Edit", $"Which editor for \"{file}\"?", null);
        var list = new ListBox { Margin = new(0, 14, 0, 0), MinWidth = 380, MaxHeight = 260 };
        AutomationProperties.SetAutomationId(list, "Editors"); AutomationProperties.SetName(list, "Editors");
        void Add(string name, string program)
        {
            var text = new StackPanel { Margin = new(2, 3, 2, 3) };
            text.Children.Add(new TextBlock { Text = name });
            var where = new TextBlock { Text = program, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Left };
            where.SetResourceReference(TextBlock.ForegroundProperty, "Quiet");
            text.Children.Add(where);
            var item = new ListBoxItem { Content = text, Tag = program, ToolTip = program };
            AutomationProperties.SetName(item, name);
            item.MouseDoubleClick += (_, _) => box.DialogResult = true;
            list.Items.Add(item);
        }
        foreach (var e in found) Add(e.Name, e.Program);
        if (usual is not null && !found.Any(e => e.Program.Equals(usual, StringComparison.OrdinalIgnoreCase)) && System.IO.File.Exists(usual)) Add(System.IO.Path.GetFileNameWithoutExtension(usual), usual);
        list.SelectedItem = list.Items.Cast<ListBoxItem>().FirstOrDefault(i => usual?.Equals((string)i.Tag, StringComparison.OrdinalIgnoreCase) == true) ?? list.Items.Cast<ListBoxItem>().FirstOrDefault();
        var more = new Button { Content = "Choose a program...", HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 8, 0, 0) };
        AutomationProperties.SetAutomationId(more, "ChooseProgram");
        more.Click += (_, _) =>
        {
            var pick = new Microsoft.Win32.OpenFileDialog { Title = "Choose an editor", Filter = "Programs (*.exe)|*.exe", CheckFileExists = true };
            if (pick.ShowDialog(box) != true) return;
            Add(System.IO.Path.GetFileNameWithoutExtension(pick.FileName), pick.FileName);
            list.SelectedIndex = list.Items.Count - 1;
            list.ScrollIntoView(list.SelectedItem);
        };
        var keep = new CheckBox { Content = "Always use this editor. Shift+F4 asks again.", IsChecked = remember, Margin = new(0, 14, 0, 0) };
        AutomationProperties.SetAutomationId(keep, "RememberEditor");
        box.Body.Children.Add(list); box.Body.Children.Add(more); box.Body.Children.Add(keep);
        var yes = box.Answer("Edit", () => box.DialogResult = true, isDefault: true);
        box.Answer("Cancel", null, isCancel: true);
        list.SelectionChanged += (_, _) => yes.IsEnabled = list.SelectedItem is not null;
        yes.IsEnabled = list.SelectedItem is not null;
        box.Loaded += (_, _) => (list.SelectedItem as ListBoxItem ?? (UIElement)more).Focus();
        return box.Ask() && list.SelectedItem is ListBoxItem { Tag: string program } ? (program, keep.IsChecked == true) : null;
    }

    public void Synchronise(SyncModel model) => new SyncWindow(model) { Owner = owner }.ShowDialog();

    public void Error(string title, string text) => ShowError(owner, title, text);

    public static void ShowError(Window? owner, string title, string text)
    {
        var box = new Box(owner, "MacSCP", title, text);
        box.Answer("Close", () => box.DialogResult = true, isDefault: true, isCancel: true);
        box.Ask();
    }

    public Rights? Properties(FileProperties p)
    {
        var box = new Box(owner, "Properties", p.Name, null);
        var table = box.Table();
        foreach (var (label, value) in new[] { ("Kind", p.Kind), ("Folder", p.Location), ("Size", p.Measure is null ? p.Size : ""), ("Modified", p.Modified), ("Points to", p.LinkTarget ?? "") })
            if (value.Length > 0) box.Line(table, label, value);
        if (p.Measure is { } measure) Count(box, table, measure);
        if (p.Permissions is not { } mode)
        {
            box.Answer("Close", () => box.DialogResult = true, isDefault: true, isCancel: true);
            box.Ask();
            return null;
        }

        var grid = new UniformGrid { Columns = 3, HorizontalAlignment = HorizontalAlignment.Left };
        var octal = new TextBox { MaxLength = 4, Width = 72, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 6, 0, 0) };
        AutomationProperties.SetAutomationId(octal, "Octal"); AutomationProperties.SetName(octal, "Rights as a number");
        var inside = new CheckBox { Content = "Also for everything inside", Margin = new(0, 6, 0, 0) };
        AutomationProperties.SetAutomationId(inside, "Inside");
        var boxes = new CheckBox[9];
        bool busy = false;
        int before = mode;
        Button set = null!;
        string[] who = ["Owner", "Group", "Others"], what = ["read", "write", "run or open"];
        for (int i = 0; i < 9; i++)
        {
            boxes[i] = new CheckBox { Content = char.ToUpper(what[i % 3][0]) + what[i % 3][1..], MinWidth = 0, Margin = new(0, 0, 14, 0) };
            AutomationProperties.SetName(boxes[i], $"{who[i / 3]} can {what[i % 3]}");
            boxes[i].Click += (_, _) => { mode = mode & ~0x1FF | Enumerable.Range(0, 9).Where(n => boxes[n].IsChecked == true).Sum(n => 0x100 >> n); Show(); };
        }
        for (int row = 0; row < 3; row++)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            for (int c = 0; c < 3; c++) line.Children.Add(boxes[row * 3 + c]);
            box.Line(table, who[row], line);
        }
        box.Line(table, "As a number", octal);
        if (p.HasInside)
        {
            box.Line(table, "", inside);
            box.Line(table, "", "Folders inside can then also be opened by everyone who may read them.");
            inside.Click += (_, _) => Show();
        }
        set = box.Answer("Change rights", () => box.DialogResult = true, isDefault: true);
        box.Answer("Close", null, isCancel: true);
        void Show()
        {
            busy = true;
            for (int i = 0; i < 9; i++) boxes[i].IsChecked = (mode & (0x100 >> i)) != 0;
            octal.Text = Convert.ToString(mode, 8).PadLeft(3, '0');
            Allow();
            busy = false;
        }
        octal.TextChanged += (_, _) =>
        {
            if (busy) return;
            if (octal.Text.Length < 3 || octal.Text.Any(c => c is < '0' or > '7')) { set.IsEnabled = false; return; }
            int caret = octal.CaretIndex;
            mode = Convert.ToInt32(octal.Text, 8);
            busy = true;
            for (int i = 0; i < 9; i++) boxes[i].IsChecked = (mode & (0x100 >> i)) != 0;
            busy = false;
            octal.CaretIndex = caret;
            Allow();
        };
        void Allow() => set.IsEnabled = mode != before || p.Kind.Length == 0 || inside.IsChecked == true;
        Show();
        return box.Ask() ? new Rights(mode, inside.IsChecked == true) : null;
    }

    // ---- asked by the core, from its own threads

    public Task<HostKeyDecision> DecideAsync(HostKeyInfo info, CancellationToken ct) => OnUiAsync(ct, HostKeyDecision.Reject, box =>
    {
        var result = HostKeyDecision.Reject;
        var table = box.Table();
        box.Line(table, "Server", info.Port == 22 ? info.Host : $"{info.Host}, port {info.Port}");
        box.Line(table, "Key type", info.KeyType);
        var print = new TextBox { Text = info.Fingerprint, IsReadOnly = true, FontFamily = new("Cascadia Mono, Consolas"), Margin = new(0, 3, 0, 3) };
        AutomationProperties.SetName(print, "Fingerprint");
        box.Line(table, "Fingerprint", print);
        box.Answer("Trust and remember", () => { result = HostKeyDecision.TrustAndSave; box.DialogResult = true; });
        box.Answer("Trust once", () => { result = HostKeyDecision.TrustOnce; box.DialogResult = true; });
        var no = box.Answer("Do not connect", null, isCancel: true);
        box.Loaded += (_, _) => no.Focus();
        box.Ask();
        return result;
    }, "New server", "Is this the right server?", "This PC has never connected to it. Compare the fingerprint with one you got from its administrator. If they differ, someone may be listening in.");

    public Task<ConflictDecision> ResolveAsync(ConflictInfo info, CancellationToken ct) => OnUiAsync(ct, new ConflictDecision(ConflictAction.Cancel), box =>
    {
        var action = ConflictAction.Cancel;
        // Servers keep whole seconds and some disks two, so a smaller difference says nothing.
        static string Newer(DateTimeOffset a, DateTimeOffset b) => a - b >= TimeSpan.FromSeconds(2) ? ", newer" : "";
        bool up = info.Direction == TransferDirection.Upload;
        var table = box.Table();
        box.Line(table, up ? "On this PC" : "On the server", $"{(info.SourceIsFolder ? "Folder" : Format.Size(info.SourceSize))}, {Format.Time(info.SourceModified)}" + Newer(info.SourceModified, info.DestinationModified));
        box.Line(table, up ? "On the server" : "On this PC", $"{Format.Size(info.DestinationSize)}, {Format.Time(info.DestinationModified)}" + Newer(info.DestinationModified, info.SourceModified));
        var all = new CheckBox { Content = $"Do the same for the {(info.DestinationIsLink ? "other links" : "rest")} of this transfer", Margin = new(0, 14, 0, 0) };
        AutomationProperties.SetAutomationId(all, "ForAll");
        box.Body.Children.Add(all);
        foreach (var (text, choice) in new[] { ("Replace", ConflictAction.Overwrite), ("Keep both", ConflictAction.KeepBoth), ("Skip", ConflictAction.Skip) })
            box.Answer(text, () => { action = choice; box.DialogResult = true; });
        var no = box.Answer("Cancel transfer", null, isCancel: true);
        box.Loaded += (_, _) => no.Focus();
        box.Ask();
        return new(action, all.IsChecked == true);
    }, "File exists", $"\"{info.Name}\" is already there", info.DestinationIsLink ? $"\"{info.Name}\" is a link. Replacing it removes the link and puts a {(info.SourceIsFolder ? "folder" : "file")} there. What the link points at stays as it is." : null);

    // Two tabs can ask at the same time. One over the other would hide which server the visible question is about.
    private static readonly SemaphoreSlim OneQuestion = new(1);

    private async Task<T> OnUiAsync<T>(CancellationToken ct, T fallback, Func<Box, T> show, string title, string question, string? text)
    {
        try { await OneQuestion.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return fallback; }
        try { return await owner.Dispatcher.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested || !owner.IsVisible) return fallback;
            come?.Invoke();
            var box = new Box(owner, title, question, text);
            // Stopping the transfer also takes its question away.
            using var _ = ct.Register(() => owner.Dispatcher.BeginInvoke(() => { if (box.IsVisible) box.Close(); }));
            return show(box);
        }).Task.ConfigureAwait(false); }
        finally { OneQuestion.Release(); }
    }
}
