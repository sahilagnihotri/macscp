using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MacSCP.App.Models;
using MacSCP.App.Views;
using MacSCP.Core.Editing;
using MacSCP.Core.Files;
using MacSCP.Core.Tests;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

/// <summary>Copies of an earlier session that go to the server after the next login.</summary>
public sealed class LeftoverSendTests(TestServer server) : EditTestBase(server), IClassFixture<TestServer>
{
    /// <summary>A file of the server that was changed in the editor while nobody sent it, and a new login.</summary>
    private async Task<string> LeaveAsync(MainModel m, string name, string text)
    {
        var site = m.Site!;
        TestServer.Shell($"printf one > {m.Remote.Path}/{name}; chmod 640 {m.Remote.Path}/{name}");
        var e = await OpenAsync(m, name);
        Save(e, text);   // The queue is gone before anything can look at it: this thread does not let go in between.
        await m.DisconnectAsync();
        Assert.Equal(text, File.ReadAllText(e.LocalPath));
        Assert.True(await m.ConnectAsync(site, TestServer.Password, false));
        return e.LocalPath;
    }

    private static bool SendAll(LeftoversModel l) { Assert.True(l.CanSend); foreach (var r in l.Rows.ToList()) l.Send(r); return true; }

    [Fact]
    public Task A_copy_goes_to_the_server_when_the_user_says_so() => WithAsync(async (m, _) =>
    {
        var copy = await LeaveAsync(m, "a.conf", "changed");
        var path = m.Remote.Path + "/a.conf";
        _dialogs.OnLeftovers = l => { Assert.Equal("a.conf", Assert.Single(l.Rows).Name); return false; };   // Could not be shown.
        await m.OfferLeftoversAsync();
        Assert.Empty(m.Edits.Rows);
        _dialogs.OnLeftovers = SendAll;
        await m.OfferLeftoversAsync();
        Assert.Equal("Saving to the server", Assert.Single(m.Edits.Rows).State);
        await Ui.UntilAsync(() => m.Edits.Rows.Count == 0, "the copy to arrive");   // Nobody had changed the file, so there was no question.
        Assert.Equal("changed 640", TestServer.Shell($"echo $(cat {path}) $(stat -c %a {path})"));
        Assert.False(File.Exists(copy));
        Assert.Empty(Directory.GetFileSystemEntries(m.Profile.EditRoot));
        Assert.Single(_started);   // No editor for it.
        _dialogs.OnLeftovers = _ => throw new InvalidOperationException("Nothing to ask");
        await m.OfferLeftoversAsync();
    });

    [Fact]
    public Task A_file_that_changed_on_the_server_is_asked_about_and_the_copy_stays_after_a_no() => WithAsync(async (m, _) =>
    {
        var copy = await LeaveAsync(m, "b.conf", "mine");
        var path = m.Remote.Path + "/b.conf";
        TestServer.Shell($"printf 'by another' > {path}");
        int asked = 0;
        _dialogs.OnConflict = _ => { asked++; return new(ConflictAction.Skip); };
        _dialogs.OnLeftovers = SendAll;
        await m.OfferLeftoversAsync();
        var row = m.Edits.Rows.Single();
        await ShowsAsync(row, "Not saved to the server");
        Assert.Equal((1, "by another", "mine"), (asked, Cat(path), File.ReadAllText(copy)));
        // Looked at in the editor first. From then on it is a file like any other, and stays open.
        m.Edits.OpenAgain(row);
        Assert.Equal((Notepad, copy), _started[^1]);
        _dialogs.OnConflict = _ => { asked++; return new(ConflictAction.Overwrite); };
        m.Edits.SendAgain(row);
        await Ui.UntilAsync(() => m.Edits.Rows.Count == 0 || row.State.StartsWith("Saved to the server at"), "the copy to arrive");
        Assert.Equal((2, "mine"), (asked, Cat(path)));
        Assert.Equal([row], m.Edits.Rows);
    });

    [Fact]
    public Task Keep_both_sends_it_under_another_name_and_a_file_that_is_gone_gets_its_rights_back() => WithAsync(async (m, _) =>
    {
        string path = m.Remote.Path;
        await LeaveAsync(m, "c.conf", "mine");
        TestServer.Shell($"printf 'by another' > {path}/c.conf");
        _dialogs.OnConflict = _ => new(ConflictAction.KeepBoth);
        _dialogs.OnLeftovers = SendAll;
        await m.OfferLeftoversAsync();
        await Ui.UntilAsync(() => m.Edits.Rows.Count == 0, "the copy to arrive");
        Assert.Equal("by another|mine", Cat(path + "/c.conf") + "|" + Cat(path + "/c (2).conf"));
        Assert.Empty(Directory.GetFileSystemEntries(m.Profile.EditRoot));

        await LeaveAsync(m, "d.conf", "mine too");
        TestServer.Shell($"rm {path}/d.conf");
        await m.OfferLeftoversAsync();
        await Ui.UntilAsync(() => m.Edits.Rows.Count == 0, "the copy to arrive");
        Assert.Equal("mine too 640", TestServer.Shell($"echo $(cat {path}/d.conf) $(stat -c %a {path}/d.conf)"));
    });

    [Fact]
    public Task A_copy_kept_at_the_start_is_shown_after_the_login_and_a_copy_kept_there_never_again() => WithAsync(async (m, _) =>
    {
        var copy = await LeaveAsync(m, "h.conf", "mine");
        var shown = new List<bool>();
        _dialogs.OnLeftovers = l => { shown.Add(l.CanSend); return true; };
        await m.AskAboutLeftoversAsync();
        await m.AskAboutLeftoversAsync();
        Assert.Equal([false], shown);
        await m.OfferLeftoversAsync();
        await m.OfferLeftoversAsync();
        await m.AskAboutLeftoversAsync();
        Assert.Equal([false, true], shown);
        Assert.Equal(("one", "mine"), (Cat(m.Remote.Path + "/h.conf"), File.ReadAllText(copy)));
    });

    [Fact]
    public Task Two_copies_of_one_file_do_not_replace_each_other_without_a_question() => WithAsync(async (m, _) =>
    {
        string[] copies = [await LeaveAsync(m, "g.conf", "first"), await LeaveAsync(m, "g.conf", "second")];
        int asked = 0;
        _dialogs.OnConflict = _ => { asked++; return new(ConflictAction.Skip); };
        _dialogs.OnLeftovers = SendAll;
        await m.OfferLeftoversAsync();
        await Ui.UntilAsync(() => m.Edits.Rows.Count == 1 && m.Edits.Rows[0].State.StartsWith("Not saved"), "one copy to arrive and one to stay");
        var stays = m.Edits.Rows[0].LocalPath;
        Assert.Equal(1, asked);
        Assert.Equal(new[] { "first", "second" }, new[] { Cat(m.Remote.Path + "/g.conf"), File.ReadAllText(stays) }.Order());
        Assert.Equal([stays], copies.Where(File.Exists));
    });

    [Fact]
    public Task Copies_of_another_server_are_not_offered_and_a_login_that_ends_meanwhile_sends_nothing() => WithAsync(async (m, _) =>
    {
        var folder = new EditFolder(m.Profile.EditRoot);
        var other = folder.Open(m.Remote.Path + "/e.conf", new("e.conf", FileKind.File, 3, default), new("other.example", TestServer.Port, TestServer.User));
        File.WriteAllText(other.LocalPath, "one"); other.Arrived(); File.WriteAllText(other.LocalPath, "for another server");
        Assert.False(folder.Close(other));
        _dialogs.OnLeftovers = _ => throw new InvalidOperationException("Not of this server");
        await m.OfferLeftoversAsync();

        var copy = await LeaveAsync(m, "f.conf", "mine");
        Task? gone = null;
        _dialogs.OnLeftovers = l => { gone = m.DisconnectAsync(); return SendAll(l); };
        await m.OfferLeftoversAsync();
        await gone!;
        Assert.Empty(m.Edits.Rows);
        Assert.Equal("mine", File.ReadAllText(copy));
        using var left = new LeftoversModel(folder.FindLeftovers(), new OnlyInside(server.Local), _ => { });
        Assert.Equal(["e.conf", "f.conf"], left.Rows.Select(r => r.Name).Order());   // Not put aside: the next question has it again.
    });
}

/// <summary>The dialog after the login, without a server.</summary>
public sealed class LeftoverSendDialogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("macscp-app-send-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public Task The_dialog_offers_to_send_only_after_a_login() => WindowTests.WithAsync(_root, async (w, _, _) =>
    {
        var origin = new EditOrigin("example.org", 22, "me");
        var folder = new EditFolder(new Profile(_root).EditRoot);
        foreach (var name in new[] { "a.txt", "b.txt" })
        {
            var f = folder.Open("/srv/" + name, new(name, FileKind.File, 3, default), origin);
            File.WriteAllText(f.LocalPath, "one"); f.Arrived(); File.WriteAllText(f.LocalPath, "changed");
            Assert.False(folder.Close(f));
        }
        foreach (bool login in new[] { false, true })
        {
            using var model = new LeftoversModel(folder.FindLeftovers(login ? origin : null), new OnlyInside(_root), _ => { }, canSend: login);
            var answer = w.Dispatcher.InvokeAsync(() => new Dialogs(w).Leftovers(model)).Task;
            Window? box = null;
            await Ui.UntilAsync(() => (box = Application.Current.Windows.OfType<Window>().SingleOrDefault(x => x is not MainWindow && x.IsLoaded)) is not null, "the dialog");
            var send = WindowTests.All<Button>(box!).SingleOrDefault(b => AutomationProperties.GetAutomationId(b) == "AnswerSend");
            Assert.Equal(login, send is not null);
            if (send is null) { box!.Close(); await answer; continue; }
            var list = WindowTests.All<ListBox>(box!).Single();
            var first = model.Rows[0].Name;
            send.RaiseEvent(new(ButtonBase.ClickEvent));
            Assert.Equal((1, 0), (list.Items.Count, list.SelectedIndex));
            Assert.True(box!.IsLoaded);
            send.RaiseEvent(new(ButtonBase.ClickEvent));   // The last one closes the question.
            Assert.True(await answer);
            Assert.Empty(model.Rows);
            var sent = model.TakeToSend();
            Assert.Equal(first, sent[0].Name);
            Assert.Equal(2, sent.Count);
            foreach (var l in sent) l.Dispose();
        }
    });
}
