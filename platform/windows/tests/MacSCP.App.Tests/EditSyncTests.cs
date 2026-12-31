using MacSCP.App.Models;
using MacSCP.Core.Files;
using MacSCP.Core.Sync;
using MacSCP.Core.Tests;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

/// <summary>What the tests of editing share. The editor is the test itself.</summary>
public abstract class EditTestBase(TestServer server) : MainTestBase(server)
{
    protected static readonly string Notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");

    /// <summary>Opens a file of the server in the "editor" and gives its row.</summary>
    protected async Task<EditRow> OpenAsync(MainModel m, string name)
    {
        m.Edits.Pause = TimeSpan.FromMilliseconds(80);
        if (m.Profile.LoadState().Editor.Length == 0) m.Profile.SaveState(new() { Editor = Notepad });
        int before = _started.Count;
        await m.Remote.RefreshAsync();
        await m.EditAsync(m.Remote, Row(m.Remote, name));
        await Ui.UntilAsync(() => _started.Count == before + 1, "the editor to start");
        return m.Edits.Rows.Single(r => r.LocalPath == _started[^1].File);
    }

    protected static async Task ShowsAsync(EditRow e, string state)
    {
        try { await Ui.UntilAsync(() => e.State.StartsWith(state), $"\"{state}\"", 240); }
        catch (Xunit.Sdk.XunitException x) { Assert.Fail($"{x.Message}. At the end it says \"{e.State}\""); }   // Not what it said when the wait began.
    }
    // Empty when the file is not there: a save takes the old one away a moment before the new one has its name.
    protected static string Cat(string path) => TestServer.Shell($"cat '{path}' 2>/dev/null || true");
    protected static void Save(EditRow e, string text) => File.WriteAllText(e.LocalPath, text);
}

/// <summary>Editing and synchronising, on the model and the disposable server.</summary>
public sealed class EditSyncTests(TestServer server) : EditTestBase(server), IClassFixture<TestServer>
{
    [Fact]
    public Task Each_save_in_the_editor_goes_to_the_server() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"printf one > {m.Remote.Path}/a.conf");
        await m.Remote.RefreshAsync();
        m.Edits.Pause = TimeSpan.FromMilliseconds(80);
        // The first time it asks, and remembers the answer.
        var asked = new List<string>();
        _dialogs.OnEditor = (file, found, usual, remember) =>
        {
            asked.Add($"{file} {usual ?? "none"} {remember}");
            Assert.Contains(found, e => e.Name == "Notepad");
            return (Notepad, remember);
        };
        await m.EditAsync(m.Remote, Row(m.Remote, "a.conf"));
        Assert.Equal(["a.conf none True"], asked);
        await Ui.UntilAsync(() => _started.Count == 1, "the editor");
        var e = m.Edits.Rows.Single();
        Assert.Equal((Notepad, e.LocalPath), _started[0]);
        Assert.Equal("one", File.ReadAllText(e.LocalPath));
        Assert.StartsWith(m.Profile.EditRoot, e.LocalPath);
        await ShowsAsync(e, "Open.");

        // No question about the file that is already there, not even for the second save.
        Save(e, "two and more");
        await ShowsAsync(e, "Saved to the server at");
        Assert.Equal("two and more", Cat(e.RemotePath));
        Save(e, "three");
        await Ui.UntilAsync(() => Cat(e.RemotePath) == "three", "the second save");
        await ShowsAsync(e, "Saved to the server at");
        await Task.Delay(400);
        Assert.Equal(3, m.Transfers.Rows.Count);   // Nothing is sent when nothing was saved.
        Assert.False(e.CanSend);

        // The same file again opens the same copy. "Edit with" asks, and forgets when told so.
        await m.EditAsync(m.Remote, Row(m.Remote, "a.conf"), choose: true);
        Assert.Equal(["a.conf none True", $"a.conf {Notepad} False"], asked);
        Assert.Equal(e.LocalPath, _started[1].File);
        Assert.Equal(e, m.Edits.Rows.Single());
        m.Edits.OpenAgain(e);
        Assert.Equal(3, _started.Count);

        m.Edits.Stop(e);
        Assert.Empty(m.Edits.Rows);
        Assert.False(Directory.Exists(Path.GetDirectoryName(e.LocalPath)));
        Assert.Empty(_dialogs.Said);
    });

    [Fact]
    public Task A_save_over_someone_elses_change_asks() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"printf one > {m.Remote.Path}/a.conf");
        var e = await OpenAsync(m, "a.conf");
        TestServer.Shell($"printf 'by another' > {e.RemotePath}");
        int asked = 0;
        _dialogs.OnConflict = _ => { asked++; return new(ConflictAction.Skip); };
        Save(e, "mine");
        await ShowsAsync(e, "Not saved to the server");
        Assert.True(e.IsProblem && e.CanSend);
        await Task.Delay(400);
        Assert.Equal(1, asked);   // Not once a second.
        Assert.Equal("by another", Cat(e.RemotePath));

        // "Keep both" leaves the other one alone, now and with the next save.
        _dialogs.OnConflict = _ => { asked++; return new(ConflictAction.KeepBoth); };
        m.Edits.SendAgain(e);
        await ShowsAsync(e, "Saved to the server as \"a (2).conf\"");
        Assert.Equal("by another|mine", Cat(e.RemotePath) + "|" + Cat(m.Remote.Path + "/a (2).conf"));
        _dialogs.OnConflict = _ => { asked++; return new(ConflictAction.Overwrite); };
        Save(e, "mine again");
        await ShowsAsync(e, "Saved to the server at");
        Assert.Equal(3, asked);
        Assert.Equal("mine again", Cat(e.RemotePath));
        Save(e, "and again");   // Mine since the last save.
        await Ui.UntilAsync(() => Cat(e.RemotePath) == "and again", "the last save");
        Assert.Equal(3, asked);
    });

    [Fact]
    public Task A_save_that_failed_can_be_started_again_from_the_queue() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"mkdir {m.Remote.Path}/locked; printf one > {m.Remote.Path}/locked/a.conf");
        await m.Remote.GoAsync(m.Remote.Path + "/locked");
        var e = await OpenAsync(m, "a.conf");
        TestServer.Shell($"chmod 555 {m.Remote.Path}; chmod 444 {e.RemotePath}");
        Save(e, "two");
        await ShowsAsync(e, "Not saved to the server");
        Assert.Contains("ermission", e.State);
        // Leaving now would lose sight of the change, so it warns and tells where the copy is.
        _dialogs.OnConfirm = _ => false;
        Assert.False(m.ConfirmLeaving("Quit"));
        var said = _dialogs.Said.Last();
        Assert.StartsWith("\"a.conf\" is open in an editor|", said);
        Assert.Contains(e.LocalPath, said);
        Assert.EndsWith("|Quit|True", said);
        TestServer.Shell($"chmod 755 {m.Remote.Path}; chmod 644 {e.RemotePath}");
        m.Transfers.Continue([m.Transfers.Rows[^1]]);
        await ShowsAsync(e, "Saved to the server at");
        Assert.False(e.IsProblem);
        Assert.Equal("two", Cat(e.RemotePath));
        Assert.False(m.ConfirmLeaving("Quit"));
        Assert.EndsWith("So save and close the files in the editor first.|Quit|False", _dialogs.Said.Last());
    });

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public Task Stopping_an_opening_leaves_nothing_behind(bool inTheList) => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path}; dd if=/dev/zero of=big bs=1M count=300 2>/dev/null");
        await m.Remote.RefreshAsync(); m.Profile.SaveState(new() { Editor = Notepad }); _dialogs.OnConfirm = _ => true;
        int stayed = 0;
        for (int i = 0; i < 3; i++)   // Sometimes the part file is closed at once, and then nothing can go wrong.
        {
            await m.EditAsync(m.Remote, Row(m.Remote, "big"));
            await Ui.UntilAsync(() => m.Transfers.Rows.Count == i + 1 && m.Transfers.Rows[i].Job.BytesDone > 0, "the start");
            if (inTheList) m.Transfers.Cancel([m.Transfers.Rows[i]]); else m.Edits.Stop(m.Edits.Rows[0]);
            stayed += m.Edits.Rows.Count;   // Until the transfer has ended, or its part file would stay behind.
            await Ui.UntilAsync(() => m.Edits.Rows.Count == 0, "the row to go");
            Assert.Empty(Directory.GetFileSystemEntries(m.Profile.EditRoot));
        }
        Assert.NotEqual(0, stayed);
        Assert.Empty(_started);
    });

    [Fact]
    public Task An_opening_that_waits_or_failed_can_be_tried_again() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path}; printf 1 > s; chmod 0 s; dd if=/dev/zero of=big bs=1M count=300 2>/dev/null"); await m.Remote.RefreshAsync();
        m.Profile.SaveState(new() { Editor = Notepad }); _dialogs.OnConfirm = _ => true;
        await m.EditAsync(m.Remote, Row(m.Remote, "s")); await ShowsAsync(m.Edits.Rows[0], "Not opened");
        TestServer.Shell($"chmod 644 {m.Remote.Path}/s");
        await m.EditAsync(m.Remote, Row(m.Remote, "s"));
        await Ui.UntilAsync(() => _started.Count == 1, "the editor");
        Assert.Equal("1", File.ReadAllText(m.Edits.Rows.Single().LocalPath));

        await m.EditAsync(m.Remote, Row(m.Remote, "big"));
        var e = m.Edits.Rows[1];
        await Ui.UntilAsync(() => m.Transfers.Rows[^1].Job.BytesDone > 0, "the start");
        m.Transfers.Pause([m.Transfers.Rows[^1]]);
        await ShowsAsync(e, "Not opened: paused");
        m.Transfers.Continue([m.Transfers.Rows[^1]]);
        await Ui.UntilAsync(() => _started.Count == 2, "the editor", 600);   // 300 MB can take minutes on a busy PC.
        await ShowsAsync(e, "Open.");
        Assert.Equal(300 << 20, new FileInfo(e.LocalPath).Length);
    });

    [Fact]
    public async Task Saves_ask_nothing_when_only_the_transfers_have_a_connection()
    {
        using var proxy = new CuttableProxy();
        await WithAsync(async (m, _) =>
        {
            TestServer.Shell($"printf 1 > {m.Remote.Path}/a"); var e = await OpenAsync(m, "a");
            await ShowsAsync(e, "Open.");
            proxy.Cut();
            foreach (var text in new[] { "one", "two and", "and three" })   // A question would fail the test.
            {
                Save(e, text);
                await Ui.UntilAsync(() => Cat(e.RemotePath) == text, text);
                await Ui.UntilAsync(() => !EditsModel.IsUnsent(e), "the end of the save");
            }
        }, s => s with { Port = proxy.Port });
    }

    [Fact]
    public Task A_new_login_while_the_old_session_still_ends_keeps_its_own_edits() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path}; printf 1 > a; printf 1 > old; printf 1 > held");
        File.WriteAllText(Path.Combine(m.Local.Path, "held"), "x"); await m.Local.RefreshAsync();
        var old = await OpenAsync(m, "old");
        // Holds up the end of the queue, as a server that does not answer does.
        using var go = new ManualResetEventSlim();
        _dialogs.OnConflict = _ => { go.Wait(TimeSpan.FromMinutes(10)); return new(ConflictAction.Skip); };
        m.Transfer(m.Local, [Row(m.Local, "held")]);
        await Ui.UntilAsync(() => m.Transfers.Rows[^1].Job.State == TransferState.WaitingForDecision, "the question");
        var site = m.Site!;
        var leaving = m.DisconnectAsync();
        try
        {
            Assert.True(await m.ConnectAsync(site, TestServer.Password, false));
            var e = await OpenAsync(m, "a");
            Assert.False(leaving.IsCompleted);   // Or this test shows nothing.
            go.Set();
            await leaving;
            Assert.Equal([e], m.Edits.Rows);
            Assert.False(File.Exists(old.LocalPath));
            Save(e, "my work");
            await ShowsAsync(e, "Saved to the server at");
            Assert.Equal("my work", Cat(e.RemotePath));
        }
        finally { go.Set(); }
    });

    [Fact]
    public Task The_copy_stays_when_the_server_does_not_have_it() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path}; printf 1 > sent; printf 1 > unsent; printf 1 > stopped");
        var sent = await OpenAsync(m, "sent"); var unsent = await OpenAsync(m, "unsent"); var stopped = await OpenAsync(m, "stopped");
        _dialogs.OnConflict = _ => new(ConflictAction.Skip);
        TestServer.Shell($"cd {m.Remote.Path}; printf other > unsent; printf other > stopped");
        Save(unsent, "22"); Save(stopped, "22");
        await ShowsAsync(unsent, "Not saved"); await ShowsAsync(stopped, "Not saved");
        _dialogs.OnConfirm = _ => false;
        m.Edits.Stop(stopped);
        Assert.Contains(stopped, m.Edits.Rows);
        _dialogs.OnConfirm = _ => true;
        m.Edits.Stop(stopped);
        Assert.DoesNotContain(stopped, m.Edits.Rows);
        await m.DisconnectAsync();
        Assert.Empty(m.Edits.Rows);
        Assert.False(File.Exists(sent.LocalPath));
        Assert.Equal("2222", File.ReadAllText(unsent.LocalPath) + File.ReadAllText(stopped.LocalPath));
    });

    [Fact]
    public Task A_link_is_followed_and_stays_a_link() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path}; mkdir real; printf one > real/file; ln -s real/file link; ln -s real folder; ln -s nowhere broken");
        var e = await OpenAsync(m, "link");
        Assert.EndsWith("/real/file", e.RemotePath);
        Save(e, "two");
        await ShowsAsync(e, "Saved to the server at");
        Assert.Equal("two real/file", TestServer.Shell($"cd {m.Remote.Path}; echo $(cat real/file) $(readlink link)"));
        await m.EditAsync(m.Remote, Row(m.Remote, "folder"));
        await m.EditAsync(m.Remote, Row(m.Remote, "broken"));
        await m.EditAsync(m.Remote, Row(m.Remote, "real"));   // A folder is not for editing.
        await m.EditAsync(m.Remote, Row(m.Remote, ".."));
        Assert.Equal(2, _dialogs.Errors.Count);
        Assert.Contains("not a regular file", _dialogs.Errors[0]);
        Assert.Single(_started);
    });

    [Fact]
    public Task Opens_only_what_can_be_edited() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path}; dd if=/dev/zero of=large bs=1M count=21 2>/dev/null; printf 1 > secret; chmod 000 secret; printf 1 > other");
        File.WriteAllText(Path.Combine(m.Local.Path, "here.txt"), "1");
        await m.Local.RefreshAsync(); await m.Remote.RefreshAsync();
        // A program that is gone is asked for again.
        m.Profile.SaveState(new() { Editor = @"C:\gone\editor.exe", Width = 1234 });
        _dialogs.OnEditor = (_, _, usual, _) => { Assert.Equal(@"C:\gone\editor.exe", usual); return null; };
        await m.EditAsync(m.Local, Row(m.Local, "here.txt"));
        await m.EditAsync(m.Remote, Row(m.Remote, "other"));
        Assert.Empty(_started);
        _dialogs.OnEditor = (_, _, _, _) => (Notepad, false);   // For this time only.
        await m.EditAsync(m.Local, Row(m.Local, "here.txt"));
        Assert.Equal([(Notepad, Path.Combine(m.Local.Path, "here.txt"))], _started);
        Assert.Equal(@"C:\gone\editor.exe", m.Profile.LoadState().Editor);
        _started.Clear();
        _dialogs.OnEditor = (_, _, _, _) => (Notepad, true);
        await m.EditAsync(m.Local, Row(m.Local, "here.txt"));
        Assert.Equal([(Notepad, Path.Combine(m.Local.Path, "here.txt"))], _started);
        Assert.Equal((Notepad, 1234), (m.Profile.LoadState().Editor, m.Profile.LoadState().Width));

        _dialogs.OnConfirm = t => { Assert.Equal("\"large\" has 21.0 MB", t.Replace(',', '.')); return false; };
        await m.EditAsync(m.Remote, Row(m.Remote, "large"));
        Assert.Single(_dialogs.Said);
        Assert.Empty(m.Edits.Rows);
        Assert.Empty(m.Transfers.Rows);

        await m.EditAsync(m.Remote, Row(m.Remote, "secret"));
        var e = m.Edits.Rows.Single();
        await ShowsAsync(e, "Not opened: ");
        Assert.False(e.IsHere || e.CanSend);
        m.Edits.OpenAgain(e);
        Assert.Single(_started);
        m.Edits.Stop(e);
        Assert.Empty(m.Edits.Rows);
        Assert.Empty(Directory.GetDirectories(m.Profile.EditRoot));
    });

    [Fact]
    public Task Nothing_is_written_into_a_folder_that_was_swapped_for_a_link() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path}; mkdir work victim work/sub victim/sub; printf one > work/a.conf; printf precious > victim/a.conf");
        File.WriteAllText(Path.Combine(m.Local.Path, "up"), "1"); File.WriteAllText(Path.Combine(m.Local.Path, "synced"), "1");
        var top = m.Remote.Path;
        await m.Local.RefreshAsync(); await m.Remote.GoAsync(top + "/work");
        var e = await OpenAsync(m, "a.conf");
        var s = Sync(m);
        await s.CompareAsync();
        TestServer.Shell($"cd {top}; mv work moved; ln -s victim work");
        Save(e, "two");
        await ShowsAsync(e, "Not saved to the server");
        Assert.Contains("replaced", e.State);
        m.Transfer(m.Local, [Row(m.Local, "up")]);
        m.Upload([Path.Combine(m.Local.Path, "up")]);
        m.Transfer(m.Local, [Row(m.Local, "up")], folder: top + "/work/sub");
        m.Upload([Path.Combine(m.Local.Path, "up")], top + "/work/sub");
        Assert.True(await s.RunAsync());
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 8 && m.Transfers.Rows.All(r => !r.Job.State.IsActive()), "all to end");
        Assert.Equal(7, m.Transfers.Rows.Count(r => r.Job.State == TransferState.Failed && r.State.Contains("replaced")));
        Assert.Equal("a.conf sub precious", TestServer.Shell($"cd {top}/victim; echo $(ls) $(ls -A sub) $(cat a.conf)"));
    });

    [Theory]
    [InlineData("work")]
    [InlineData("door")]   // A link that leads there.
    public Task A_drop_on_a_link_or_the_way_up_goes_where_that_folder_was(string way) => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path}; mkdir -p work/sub victim/sub; ln -s work door");
        File.WriteAllText(Path.Combine(m.Local.Path, "up"), "1"); File.WriteAllText(Path.Combine(m.Local.Path, "in"), "2"); await m.Local.RefreshAsync();
        var top = m.Remote.Path;
        await m.Remote.RefreshAsync();
        m.Transfer(m.Local, [Row(m.Local, "in")], folder: $"{top}/{way}");
        await m.Remote.GoAsync($"{top}/{way}/sub");
        m.Transfer(m.Local, [Row(m.Local, "up")], folder: $"{top}/{way}");
        await IdleAsync(m);
        Assert.Equal("2 1", TestServer.Shell($"cd {top}/work; echo $(cat in) $(cat up)"));
        TestServer.Shell($"cd {top}; mv {way} moved; ln -s victim {way}");
        m.Transfer(m.Local, [Row(m.Local, "up")], folder: $"{top}/{way}");
        m.Upload([Path.Combine(m.Local.Path, "up")], $"{top}/{way}");
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 4 && m.Transfers.Rows.All(r => !r.Job.State.IsActive()), "all to end");
        Assert.Equal(2, m.Transfers.Rows.Count(r => r.Job.State == TransferState.Failed && r.State.Contains("replaced")));
        Assert.Equal("sub", TestServer.Shell($"ls {top}/victim"));
    });

    [Fact]
    public Task A_drop_on_the_way_up_of_this_PC_goes_where_that_folder_was() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"printf 1 > {m.Remote.Path}/down"); await m.Remote.RefreshAsync();
        string top = m.Local.Path, work = Path.Combine(top, "work"), victim = Path.Combine(top, "victim");
        Directory.CreateDirectory(Path.Combine(work, "sub")); Directory.CreateDirectory(Path.Combine(victim, "sub"));
        await m.Local.GoAsync(Path.Combine(work, "sub"));
        Directory.Move(work, Path.Combine(top, "moved")); Junction.Create(work, victim);
        m.Transfer(m.Remote, [Row(m.Remote, "down")], folder: work);
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 1 && !m.Transfers.Rows[0].Job.State.IsActive(), "the end");
        Assert.Contains("replaced", m.Transfers.Rows[0].State);
        Assert.Equal([Path.Combine(victim, "sub")], Directory.GetFileSystemEntries(victim));
        // The list of drives is no folder.
        await m.Local.GoAsync(Path.GetPathRoot(top)!);
        Assert.False(m.Transfer(m.Remote, [Row(m.Remote, "down")], folder: LocalSource.Drives));
        Assert.Contains("drive", m.Local.Error);
    });

    [Fact]
    public Task Compare_marks_what_differs_on_both_sides() => WithAsync(async (m, _) =>
    {
        foreach (var n in new[] { "same", "mine", "size" }) File.WriteAllText(Path.Combine(m.Local.Path, n), n);
        await m.Local.RefreshAsync();
        m.Transfer(m.Local, [.. m.Local.Rows]);
        await IdleAsync(m);
        TestServer.Shell($"cd {m.Remote.Path}; rm mine; printf longer > size; printf 1 > theirs");
        await m.Remote.RefreshAsync();
        IReadOnlyCollection<string> here = [], there = [];
        m.Local.SelectRequested += (n, keep) => here = n; m.Remote.SelectRequested += (n, keep) => there = n;
        m.Compare();
        Assert.Equal(["mine", "size"], here.Order());
        Assert.Equal(["size", "theirs"], there.Order());
        Assert.Empty(_dialogs.Errors);
        TestServer.Shell($"cd {m.Remote.Path}; rm size theirs"); File.Delete(Path.Combine(m.Local.Path, "size")); File.Delete(Path.Combine(m.Local.Path, "mine"));
        await m.Local.RefreshAsync(); await m.Remote.RefreshAsync();
        m.Compare();
        Assert.Empty(here); Assert.Empty(there);
        Assert.StartsWith("No differences", Assert.Single(_dialogs.Errors));
    });

    private SyncModel Sync(MainModel m) { m.Synchronise(); return _dialogs.Synchronised[^1]; }
    private static string[] Told(SyncModel s) => [.. s.Rows.Select(r => $"{r.Path}: {r.Action}{(r.IsTicked ? "" : ", not ticked")}")];

    [Fact]
    public Task Makes_the_server_like_this_PC() => WithAsync(async (m, _) =>
    {
        Directory.CreateDirectory(Path.Combine(m.Local.Path, "sub"));
        File.WriteAllText(Path.Combine(m.Local.Path, "new"), "new"); File.WriteAllText(Path.Combine(m.Local.Path, "sub", "newer"), "newer");
        TestServer.Shell($"cd {m.Remote.Path}; mkdir sub old; printf 1 > sub/newer; touch -d '2020-01-01 00:00:00' sub/newer; printf 1 > old/x; printf 1 > gone; ln -s gone link");
        await m.Local.RefreshAsync(); await m.Remote.RefreshAsync();
        var s = Sync(m);
        Assert.False(s.CanRun);
        await s.CompareAsync();
        Assert.Equal(["link: Leave alone, not ticked", "new: Upload", "sub/newer: Upload"], Told(s));
        s.Subfolders = false;   // The list no longer fits.
        Assert.Empty(s.Rows);
        Assert.False(s.CanRun || await s.RunAsync());
        await s.CompareAsync();
        Assert.Equal(["link: Leave alone, not ticked", "new: Upload"], Told(s));
        s.Subfolders = true;
        await s.CompareAsync();
        s.Delete = true;
        Assert.False(s.IsCompared || s.CanRun);
        await s.CompareAsync();
        Assert.Equal(["gone: Delete on the server", "link: Leave alone, not ticked", "new: Upload", "old: Delete on the server", "sub/newer: Upload"], Told(s));
        Assert.Equal("5 differences. Ticked: 2 to upload, 2 to delete on the server.", s.Status);
        Assert.True(s.AllTicked);
        s.Tick(s.Rows, false);
        Assert.False(s.CanRun);
        Assert.False(s.Rows[1].IsTicked);
        s.Tick(s.Rows, true);
        Assert.False(s.Rows[1].IsTicked);   // What is left alone cannot be ticked.
        s.Rows[0].IsTicked = false;
        Assert.Null(s.AllTicked);

        // Deleting asks once more. After "no" nothing at all happened.
        _dialogs.OnConfirm = t => { Assert.Equal("Delete \"old\"?", t); return false; };
        Assert.False(await s.RunAsync());
        Assert.Empty(m.Transfers.Rows);
        Assert.Equal("gone link old sub", TestServer.Shell($"echo $(ls {m.Remote.Path})"));
        Assert.DoesNotContain("Other users", _dialogs.Said.Last());
        TestServer.Shell($"chmod 777 {m.Remote.Path}");
        _dialogs.OnConfirm = _ => true;
        Assert.True(await s.RunAsync());
        Assert.Contains("Other users of the server can write to this folder", _dialogs.Said.Last());
        await IdleAsync(m);
        Assert.Equal("gone link new sub newer", TestServer.Shell($"echo $(ls {m.Remote.Path}) $(cat {m.Remote.Path}/sub/newer)"));
        Assert.Contains("cannot be undone", _dialogs.Said.Last());
        Assert.Empty(_dialogs.Errors);
        Assert.DoesNotContain(m.Remote.Rows, r => r.Name == "old");
    });

    [Fact]
    public Task Makes_this_PC_like_the_server() => WithAsync(async (m, remover) =>
    {
        File.WriteAllText(Path.Combine(m.Local.Path, "extra"), "1"); File.WriteAllText(Path.Combine(m.Local.Path, "kept"), "1");
        TestServer.Shell($"cd {m.Remote.Path}; printf server > down");
        await m.Local.RefreshAsync(); await m.Remote.RefreshAsync();
        var s = Sync(m);
        (s.Direction, s.Delete) = (SyncDirection.ToThisPc, true);
        await s.CompareAsync();
        Assert.Equal(["down: Download", "extra: Delete on this PC", "kept: Delete on this PC"], Told(s));
        // It changed after the comparison, so it is not deleted, and the user hears of it.
        File.WriteAllText(Path.Combine(m.Local.Path, "kept"), "changed");
        _dialogs.OnConfirm = _ => true;
        Assert.True(await s.RunAsync());
        await IdleAsync(m);
        Assert.Contains("Recycle Bin", _dialogs.Said.Single());
        Assert.Equal([Path.Combine(m.Local.Path, "extra")], remover.Removed);
        Assert.Contains("changed since the comparison", Assert.Single(_dialogs.Errors));
        Assert.Equal("server", File.ReadAllText(Path.Combine(m.Local.Path, "down")));

        // Both ways never deletes.
        s.Direction = SyncDirection.Both;
        Assert.False(s.Delete || s.CanDelete);
        s.Delete = true;
        Assert.False(s.Delete);
        await s.CompareAsync();
        Assert.Equal(["kept: Upload"], Told(s));
    });

    [Fact]
    public Task Synchronising_runs_once_and_can_be_stopped() => WithAsync(async (m, _) =>
    {
        File.WriteAllText(Path.Combine(m.Local.Path, "new"), "n"); TestServer.Shell($"mkdir {m.Remote.Path}/old"); await m.Local.RefreshAsync(); await m.Remote.RefreshAsync();
        var s = Sync(m); s.Delete = true; await s.CompareAsync();
        // Stopped before the question: nothing happens at all.
        var one = s.RunAsync();
        Assert.True(s.IsBusy); Assert.False(s.CanRun);
        Assert.False(await s.RunAsync());
        s.Stop();
        Assert.False(await one);
        Assert.Empty(m.Transfers.Rows); Assert.Empty(_dialogs.Said);
        Assert.False(s.IsBusy); Assert.True(s.CanRun);
        _dialogs.OnConfirm = _ => { s.Stop(); return true; };
        Assert.True(await s.RunAsync());
        await IdleAsync(m);
        Assert.Contains("Copies that were started go on in the list of transfers", Assert.Single(_dialogs.Errors));
        Assert.Equal("new old", TestServer.Shell($"echo $(ls {m.Remote.Path})"));
        Assert.Single(m.Transfers.Rows);
    });

    [Fact]
    public Task A_comparison_that_fails_or_is_stopped_offers_nothing() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"mkdir {m.Remote.Path}/a; printf 1 > {m.Remote.Path}/b");
        await m.Remote.RefreshAsync();
        var s = Sync(m);
        var running = s.CompareAsync();
        Assert.True(s.IsBusy);
        s.Stop();
        await running;
        Assert.Equal("The comparison was stopped.", s.Status);
        Assert.False(s.IsCompared || s.IsBusy || s.CanRun);
        // Stopped when everything was read, but before the list is shown.
        running = s.CompareAsync();
        Thread.Sleep(1500);   // Holds up this thread, which is the one that shows it.
        s.Stop();
        await running;
        Assert.Equal("The comparison was stopped.", s.Status);
        Assert.Empty(s.Rows);
        TestServer.Shell($"rm -r {m.Remote.Path}");
        await s.CompareAsync();
        Assert.NotNull(s.Problem);
        Assert.Empty(s.Rows);
        await m.DisconnectAsync();
        m.Synchronise();
        m.Compare();
        Assert.Single(_dialogs.Synchronised);   // Nothing to compare with.
    });
}

/// <summary>Alone, because it waits for real attempts to connect and the others need not wait for it.</summary>
public sealed class OfflineEditTests(TestServer server) : EditTestBase(server), IClassFixture<TestServer>
{
    [Fact]
    public async Task A_save_without_a_connection_says_so_and_goes_on_later()
    {
        var proxy = new CuttableProxy();
        await WithAsync(async (m, _) =>
        {
            TestServer.Shell($"cd {m.Remote.Path}; printf 1 > a; printf 1 > b");
            var a = await OpenAsync(m, "a"); var b = await OpenAsync(m, "b");
            await ShowsAsync(b, "Open.");
            int port = proxy.Port;
            proxy.Dispose();
            Save(a, "two"); Save(b, "two");
            // The one that was tried fails, and the other one waits.
            await Ui.UntilAsync(() => a.State.StartsWith("Not saved to the server: ") && b.State.StartsWith("Not saved to the server: "), "both to end", 90);
            Assert.True(a.CanSend && b.CanSend);
            var waits = Assert.Single(m.Edits.Rows, r => r.State.StartsWith("Not saved to the server: paused, "));
            // The next save is a new try, and one save is one try.
            var job = m.Transfers.Rows.Single(r => r.Job.State == TransferState.Paused);
            Save(waits, "three!");
            await Ui.UntilAsync(() => job.Job.State.IsActive(), "another try");
            Assert.Equal("Saving to the server", waits.State);
            await Ui.UntilAsync(() => waits.IsProblem, "the end of that try", 90);
            // The question about leaving counts them as not saved.
            _dialogs.OnConfirm = _ => false;
            Assert.False(m.ConfirmLeaving("Quit"));
            Assert.Contains(a.LocalPath, _dialogs.Said.Last()); Assert.Contains(b.LocalPath, _dialogs.Said.Last());
            using var back = new CuttableProxy(port: port);
            m.Edits.SendAgain(a); m.Edits.SendAgain(b);
            await ShowsAsync(a, "Saved to the server at"); await ShowsAsync(b, "Saved to the server at");
            Assert.Equal(waits == a ? "three!|two" : "two|three!", Cat(a.RemotePath) + "|" + Cat(b.RemotePath));
            await Task.Delay(400);
            Assert.False(a.IsProblem || b.IsProblem || EditsModel.IsUnsent(a) || EditsModel.IsUnsent(b));
        }, s => s with { Port = proxy.Port });
    }
}
