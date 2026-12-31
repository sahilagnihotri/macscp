using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MacSCP.App.Models;
using MacSCP.App.Views;
using MacSCP.Core.Editing;
using MacSCP.Core.Files;
using MacSCP.Core.Tests;

namespace MacSCP.App.Tests;

/// <summary>The question about copies of an earlier run, without a server.</summary>
public sealed class LeftoverTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("macscp-app-left-").FullName;
    private readonly FakeDialogs _dialogs = new();
    private readonly List<string> _shown = [];
    private readonly OnlyInside _remover;
    private readonly Profile _profile;
    public LeftoverTests() => (_remover, _profile) = (new(_root), new(_root));
    public void Dispose() => Directory.Delete(_root, true);

    /// <summary>A copy as an app leaves it that ended by force.</summary>
    private string Left(string name, bool changed = true)
    {
        var folder = new EditFolder(_profile.EditRoot);
        var f = folder.Open("/srv/" + name, new(name, FileKind.File, 3, default), new("example.org", 22, "me"));
        File.WriteAllText(f.LocalPath, "one");
        f.Arrived();
        File.WriteAllText(f.LocalPath, "changed");
        Assert.False(folder.Close(f));   // It stays, and nobody looks after it any more.
        if (!changed) File.WriteAllText(f.LocalPath, "one");
        return Path.GetDirectoryName(f.LocalPath)!;
    }

    private Task AskAsync(Func<LeftoversModel, bool> answer)
    {
        _dialogs.OnLeftovers = answer;
        return new MainModel(_profile, _dialogs, _remover, SynchronizationContext.Current!) { ShowFolder = _shown.Add }.AskAboutLeftoversAsync();
    }

    [Fact]
    public Task Asks_once_and_only_about_changed_copies() => Ui.RunAsync(async () =>
    {
        int asked = 0;
        await AskAsync(_ => throw new InvalidOperationException("Nothing to ask"));
        string changed = Left("a.txt"), same = Left("b.txt", changed: false);
        await AskAsync(m =>
        {
            asked++;
            var row = Assert.Single(m.Rows);
            Assert.StartsWith("a.txt. /srv/a.txt on me@example.org. Last saved 2", row.ToString());
            m.ShowFolder(row, _dialogs);
            return false;   // It could not be shown.
        });
        Assert.Equal([changed], _shown);
        Assert.False(Directory.Exists(same));
        await AskAsync(_ => { asked++; return true; });
        await AskAsync(_ => { asked++; return true; });
        Assert.Equal(2, asked);
        Assert.Equal("changed", File.ReadAllText(Path.Combine(changed, "a.txt")));
        Assert.Empty(_remover.Removed);
    });

    [Fact]
    public Task Deletes_through_the_remover_after_a_second_question() => Ui.RunAsync(async () =>
    {
        string a = Left("a.txt"), b = Left("b.txt"), c = Left("c.txt");
        var away = Directory.CreateDirectory(Path.Combine(_root, "away")).FullName;
        File.WriteAllText(Path.Combine(away, "precious"), "");
        var link = Path.Combine(c, "in"); Junction.Create(link, away);
        await AskAsync(m =>
        {
            LeftoverRow Row(string name) => m.Rows.Single(r => r.Name == name);
            _dialogs.OnConfirm = _ => false;
            m.Delete(Row("a.txt"), _dialogs);
            Assert.True(Directory.Exists(a));
            Assert.Equal("Delete your copy of \"a.txt\"?|It may hold changes that the server does not have. It goes to the Recycle Bin.|Delete|True", _dialogs.Said.Single());
            _dialogs.OnConfirm = _ => true;
            m.Delete(Row("a.txt"), _dialogs);
            Assert.Equal([a], _remover.Removed);
            // Links are for the user to look at.
            m.Delete(Row("c.txt"), _dialogs);
            Assert.Contains("holds a link", Assert.Single(_dialogs.Errors));
            // In use: it stays in the list.
            using (File.Open(Path.Combine(b, "b.txt"), FileMode.Open, FileAccess.Read, FileShare.Read)) m.Delete(Row("b.txt"), _dialogs);
            Assert.Equal(2, _dialogs.Errors.Count);
            Assert.Equal(2, m.Rows.Count);
            m.ShowFolder(Row("b.txt"), _dialogs);
            return true;
        });
        Assert.Equal([a, b], _remover.Removed);
        Assert.False(Directory.Exists(a) || File.Exists(a + ".json"));
        Assert.True(File.Exists(Path.Combine(b, "b.txt")) && File.Exists(Path.Combine(c, "c.txt")) && File.Exists(Path.Combine(away, "precious")));
        Directory.Delete(link);
        await AskAsync(_ => throw new InvalidOperationException("Asked twice"));
    });

    [Fact]
    public Task The_dialog_offers_folder_delete_and_keep() => WindowTests.WithAsync(_root, async (w, _, _) =>
    {
        string a = Left("a.txt"), b = Left("b.txt");
        var found = new EditFolder(_profile.EditRoot).FindLeftovers();
        using var model = new LeftoversModel(found, _remover, _shown.Add);
        var answer = w.Dispatcher.InvokeAsync(() => new Dialogs(w).Leftovers(model)).Task;   // Posted, because a dialog holds up its caller.
        Window? box = null, sure = null;
        List<Window> Open() => [.. Application.Current.Windows.OfType<Window>().Where(x => x is not MainWindow && x.IsLoaded)];
        await Ui.UntilAsync(() => (box = Open().SingleOrDefault()) is not null, "the dialog");
        var list = WindowTests.All<ListBox>(box!).Single();
        Assert.Equal(model.Rows.Select(r => r.ToString()), list.Items.Cast<ListBoxItem>().Select(AutomationProperties.GetName));
        Assert.True(list.IsKeyboardFocusWithin);
        var keep = WindowTests.All<Button>(box!).Single(x => (string)x.Content == "Keep");
        Assert.True(keep is { IsDefault: true, IsCancel: true });   // Neither Enter nor Escape loses anything.
        list.SelectedIndex = 1;
        var second = model.Rows[1];
        Press(box!, "AnswerOpenfolder");
        Assert.Equal([second.Folder], _shown);
        _ = w.Dispatcher.InvokeAsync(() => Press(box!, "AnswerDelete"));
        await Ui.UntilAsync(() => (sure = Open().SingleOrDefault(x => x != box)) is not null, "the second question");
        Assert.Equal(box, sure!.Owner);
        Press(sure, "AnswerDelete");
        await Ui.UntilAsync(() => list.Items.Count == 1, "the row to go");
        Assert.Equal([second.Folder], _remover.Removed);
        Assert.Equal(0, list.SelectedIndex);
        Press(box!, "AnswerKeep");
        Assert.True(await answer);
        Assert.Single(model.Rows);
        Assert.Equal(1, new[] { a, b }.Count(Directory.Exists));
    });

    private static void Press(Window w, string id) => WindowTests.All<Button>(w).Single(b => AutomationProperties.GetAutomationId(b) == id).RaiseEvent(new(ButtonBase.ClickEvent));
}
