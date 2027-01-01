using MacSCP.App.Models;
using MacSCP.Core.Sftp;
using MacSCP.Core.Sites;
using MacSCP.Core.Tests;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

/// <summary>What the tests of the window model share. There are two classes, because the tests of one class wait for each other.</summary>
public abstract class MainTestBase(TestServer server)
{
    protected readonly TestServer server = server;
    private protected readonly List<(string Program, string File)> _started = [];
    private protected readonly FakeDialogs _dialogs = new();
    protected string L(string name) => Path.Combine(server.Local, name);

    /// <summary>A connected window model with its own folder on each side.</summary>
    private protected Task WithAsync(Func<MainModel, OnlyInside, Task> test, Func<Site, Site>? change = null, string? secret = TestServer.Password, bool connect = true) => Ui.RunAsync(async () =>
    {
        MainModel.ConnectTimeout = TimeSpan.FromSeconds(Ui.Patience);
        var id = Guid.NewGuid().ToString("N")[..8];
        var profile = new Profile(L("profile-" + id));
        Directory.CreateDirectory(L(id));
        TestServer.Shell($"mkdir {server.Remote}/{id}");
        var site = new Site { Name = "Test", Host = TestServer.Host, Port = TestServer.Port, Username = TestServer.User, Auth = SiteAuth.Password, LocalDirectory = L(id), RemoteDirectory = $"{server.Remote}/{id}" };
        site = change?.Invoke(site) ?? site;
        var remover = new OnlyInside(server.Local);
        var main = new MainModel(profile, _dialogs, remover, SynchronizationContext.Current!, server.Local, (program, file) => _started.Add((program, file)));
        try
        {
            if (connect) Assert.True(await main.ConnectAsync(site, secret, false), string.Join(" / ", _dialogs.Errors));
            await test(main, remover);
        }
        finally
        {
            await main.DisconnectAsync();
            foreach (var s in profile.Sites.All()) profile.Sites.Remove(s.Id);   // Takes the test's passwords out of Credential Manager.
        }
    });

    protected static Row Row(PaneModel pane, string name) => pane.Rows.Single(r => r.Name == name);
    // Asks the queue too, because a transfer comes into the list a moment after it was started.
    protected static Task IdleAsync(MainModel m) => Ui.UntilAsync(() => m.Transfers.Rows.Count > 0 && (m.Transfers.Queue is not { } q || q.Snapshot().Count == m.Transfers.Rows.Count) && m.Transfers.Rows.All(r => !r.Job.State.IsActive()), "transfers to end");
}

public sealed class MainTests(TestServer server) : MainTestBase(server), IClassFixture<TestServer>
{
    [Fact]
    public Task Copies_both_ways_and_shows_what_arrived() => WithAsync(async (m, _) =>
    {
        Assert.True(m.IsConnected);
        Assert.Equal("Test | MacSCP", m.WindowTitle);
        Assert.Equal(m.Remote, m.Active);
        Assert.False(m.Local.IsActive);
        File.WriteAllText(Path.Combine(m.Local.Path, "up.txt"), "from here");
        Directory.CreateDirectory(Path.Combine(m.Local.Path, "tree", "in"));
        File.WriteAllText(Path.Combine(m.Local.Path, "tree", "in", "leaf"), "leaf");
        await m.Local.RefreshAsync();
        Assert.True(m.Transfer(m.Local, [Row(m.Local, ".."), Row(m.Local, "up.txt"), Row(m.Local, "tree")]));
        await IdleAsync(m);
        await Ui.UntilAsync(() => m.Remote.Rows.Any(r => r.Name == "up.txt"), "the upload to show");
        Assert.Equal("from here|leaf", TestServer.Shell($"cat {m.Remote.Path}/up.txt; printf '|'; cat {m.Remote.Path}/tree/in/leaf"));
        Assert.Equal("All transfers finished", m.Transfers.Summary);

        TestServer.Shell($"printf there > {m.Remote.Path}/down.txt");
        await m.Remote.RefreshAsync();
        Assert.True(m.Transfer(m.Remote, [Row(m.Remote, "down.txt")]));
        await Ui.UntilAsync(() => m.Local.Rows.Any(r => r.Name == "down.txt"), "the download to show");
        Assert.Equal("there", File.ReadAllText(Path.Combine(m.Local.Path, "down.txt")));
        m.Transfers.ClearFinished();
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 0, "the list to be empty");
        Assert.Equal("No transfers", m.Transfers.Summary);
        Assert.Equal(1, _dialogs.HostKeysAsked);   // "Trust once" also covers the connections of the queue.
    });

    [Fact]
    public Task Cancelled_jobs_can_be_cleared() => WithAsync(async (m, _) =>
    {
        File.WriteAllText(Path.Combine(m.Local.Path, "same"), "1");
        TestServer.Shell($"printf 2 > {m.Remote.Path}/same");
        await m.Local.RefreshAsync();
        _dialogs.OnConflict = _ => new(ConflictAction.Cancel);
        m.Transfer(m.Local, [Row(m.Local, "same")]);
        await IdleAsync(m);
        Assert.Equal("Cancelled", m.Transfers.Rows[0].State);
        Assert.Equal("2", TestServer.Shell($"cat {m.Remote.Path}/same"));
        Assert.True(m.Transfers.HasFinished);
        m.Transfers.ClearFinished();
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 0, "the list to be empty");
    });

    [Fact]
    public Task Moving_asks_and_deletes_only_the_original() => WithAsync(async (m, remover) =>
    {
        var file = Path.Combine(m.Local.Path, "m.txt");
        File.WriteAllText(file, "move me");
        await m.Local.RefreshAsync();
        _dialogs.OnConfirm = _ => false;
        Assert.False(m.Transfer(m.Local, [Row(m.Local, "m.txt")], move: true));
        Assert.Empty(m.Transfers.Rows);
        _dialogs.OnConfirm = _ => true;
        Assert.True(m.Transfer(m.Local, [Row(m.Local, "m.txt")], move: true));
        await IdleAsync(m);
        Assert.Equal("move me", TestServer.Shell($"cat {m.Remote.Path}/m.txt"));
        Assert.Equal([file], remover.Removed);
        await Ui.UntilAsync(() => m.Local.Rows.All(r => r.Name != "m.txt"), "the original to go from the list");
    });

    [Fact]
    public Task Names_that_are_one_file_here_are_refused() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path} && printf 1 > Read && printf 2 > read");
        await m.Remote.RefreshAsync();
        Assert.False(m.Transfer(m.Remote, [Row(m.Remote, "Read"), Row(m.Remote, "read")]));
        Assert.Contains("upper and lower case", Assert.Single(_dialogs.Errors));
        Assert.Empty(m.Transfers.Rows);
    });

    [Fact]
    public Task Files_from_Explorer_go_to_the_folder_on_screen_or_under_the_mouse() => WithAsync(async (m, _) =>
    {
        Directory.CreateDirectory(L("drop")); File.WriteAllText(L(@"drop\d1"), "1"); File.WriteAllText(L(@"drop\d2"), "2");
        TestServer.Shell($"mkdir {m.Remote.Path}/into");
        Assert.True(m.Upload([L(@"drop\d1"), L("drop")]));
        Assert.False(m.Upload([L(@"drop\d2")], m.Remote.Path + "/into"));   // Not in the list, so nobody can have dropped it there.
        Assert.Contains("not in the list", m.Remote.Error);
        await m.Remote.RefreshAsync();
        Assert.True(m.Upload([L(@"drop\d2")], m.Remote.Path + "/into"));
        Assert.False(m.Upload([@"C:\"]));   // A whole drive has no name to give.
        await IdleAsync(m);
        Assert.Equal("1 1 2", TestServer.Shell($"cd {m.Remote.Path} && echo $(cat d1) $(cat drop/d1) $(cat into/d2)"));
    });

    [Fact]
    public Task Creates_renames_and_changes_rights_on_the_server() => WithAsync(async (m, _) =>
    {
        Func<string, string?>? check = null;
        _dialogs.OnText = p => { check = p; return "new dir"; };
        await m.NewFolderAsync(m.Remote);
        Assert.NotNull(check!("a/b")); Assert.NotNull(check("..")); Assert.Null(check("con"));   // Fine on a server.
        await m.NewFolderAsync(m.Remote);   // It exists now.
        Assert.Contains("Cannot create \"new dir\"", Assert.Single(_dialogs.Errors));
        _dialogs.OnText = _ => "renamed";
        await m.RenameAsync(m.Remote, Row(m.Remote, "new dir"));
        TestServer.Shell($"ln -s renamed {m.Remote.Path}/link");
        await m.Remote.RefreshAsync();
        FileProperties? shown = null;
        _dialogs.OnProperties = p => { shown = p; return Convert.ToInt32("700", 8); };
        await m.PropertiesAsync(m.Remote, [Row(m.Remote, "renamed")]);
        Assert.Equal("Folder", shown!.Kind);
        Assert.Equal("700", TestServer.Shell($"stat -c %a {m.Remote.Path}/renamed"));
        TestServer.Shell($"chmod 755 {m.Remote.Path}/renamed");
        await m.PropertiesAsync(m.Remote, [Row(m.Remote, "link")]);   // The rights of a link are those of its target, so they are not offered.
        Assert.Equal("renamed", shown.LinkTarget);
        Assert.Null(shown.Permissions);
        Assert.Equal("755", TestServer.Shell($"stat -c %a {m.Remote.Path}/renamed"));
    });

    [Fact]
    public Task Works_in_a_folder_that_was_opened_through_a_link() => WithAsync(async (m, _) =>
    {
        var root = m.Remote.Path;
        TestServer.Shell($"cd {root} && mkdir real && touch real/a real/b && chmod 644 real/a && ln -s real way");
        await m.Remote.GoAsync(root + "/way");
        Assert.Equal((root + "/way", root + "/real"), (m.Remote.Path, m.Remote.RealPath));
        _dialogs.OnConfirm = _ => true;
        _dialogs.OnProperties = _ => Convert.ToInt32("600", 8);
        await m.PropertiesAsync(m.Remote, [Row(m.Remote, "a")]);
        await m.DeleteAsync(m.Remote, [Row(m.Remote, "b")]);
        Assert.Empty(_dialogs.Errors);
        Assert.Equal("a 600", TestServer.Shell($"cd {root}/real && stat -c '%n %a' *"));
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public Task Nothing_changes_in_a_folder_that_was_swapped_since_it_was_listed(bool delete, bool duringTheQuestion) => WithAsync(async (m, _) =>
    {
        var root = m.Remote.Path;
        TestServer.Shell($"cd {root} && mkdir open private && touch open/f private/f && chmod 644 private/f");
        await m.Remote.GoAsync(root + "/open");
        void Swap() => TestServer.Shell($"cd {root} && mv open old && ln -s private open");
        _dialogs.OnConfirm = _ => { if (duringTheQuestion) Swap(); return true; };
        _dialogs.OnProperties = _ => { if (duringTheQuestion) Swap(); return Convert.ToInt32("777", 8); };
        if (!duringTheQuestion) Swap();
        await (delete ? m.DeleteAsync(m.Remote, [Row(m.Remote, "f")]) : m.PropertiesAsync(m.Remote, [Row(m.Remote, "f")]));
        Assert.Equal("644", TestServer.Shell($"stat -c %a {root}/private/f"));
        Assert.Contains("no longer the one the list shows", Assert.Single(_dialogs.Errors));
    });

    [Theory]
    [InlineData("rename")]
    [InlineData("new folder")]
    [InlineData("move a file")]
    [InlineData("move a folder")]
    public Task Nothing_is_renamed_created_or_moved_in_a_folder_that_was_swapped_since_it_was_listed(string what) => WithAsync(async (m, _) =>
    {
        var root = m.Remote.Path;
        TestServer.Shell($"cd {root} && mkdir -p open/d private/d && touch open/f private/f open/d/g private/d/g");
        await m.Remote.GoAsync(root + "/open");
        void Swap() => TestServer.Shell($"cd {root} && mv open old && ln -s private open");
        _dialogs.OnConfirm = _ => { Swap(); return true; };
        _dialogs.OnText = _ => { Swap(); return "new"; };
        if (what == "rename") await m.RenameAsync(m.Remote, Row(m.Remote, "f"));
        else if (what == "new folder") await m.NewFolderAsync(m.Remote);
        else
        {
            Assert.True(m.Transfer(m.Remote, [Row(m.Remote, what == "move a file" ? "f" : "d")], move: true));
            await m.Transfers.Queue!.WaitUntilIdleAsync();
            Assert.Equal(TransferState.Failed, Assert.Single(m.Transfers.Queue!.Snapshot()).State);
        }
        Assert.Equal("d d/g f", TestServer.Shell($"cd {root}/private && find . -mindepth 1 | sed 's,^./,,' | sort | xargs"));
        if (!what.StartsWith("move")) Assert.Contains("no longer the one the list shows", Assert.Single(_dialogs.Errors));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Nothing_is_sent_from_a_folder_of_this_PC_that_was_swapped_since_it_was_listed(bool move) => WithAsync(async (m, _) =>
    {
        var root = m.Local.Path;
        foreach (var d in new[] { "open", "private" }) { Directory.CreateDirectory(Path.Combine(root, d)); File.WriteAllText(Path.Combine(root, d, "f"), d); }
        await m.Local.GoAsync(Path.Combine(root, "open"));
        var row = Row(m.Local, "f");
        void Swap() { Directory.Move(Path.Combine(root, "open"), Path.Combine(root, "old")); Junction.Create(Path.Combine(root, "open"), Path.Combine(root, "private")); }
        _dialogs.OnConfirm = _ => { Swap(); return true; };
        if (!move) Swap();
        Assert.True(m.Transfer(m.Local, [row], move: move));
        await m.Transfers.Queue!.WaitUntilIdleAsync();
        Assert.Equal(TransferState.Failed, Assert.Single(m.Transfers.Queue!.Snapshot()).State);
        Assert.Equal("private", File.ReadAllText(Path.Combine(root, "private", "f")));
        Assert.Equal("", TestServer.Shell($"ls -A {m.Remote.Path}"));
    });

    [Fact]
    public Task Copies_from_a_folder_of_this_PC_that_was_opened_through_a_junction() => WithAsync(async (m, _) =>
    {
        var root = m.Local.Path;
        Directory.CreateDirectory(Path.Combine(root, "real")); File.WriteAllText(Path.Combine(root, "real", "f"), "x");
        Junction.Create(Path.Combine(root, "way"), Path.Combine(root, "real"));
        await m.Local.GoAsync(Path.Combine(root, "way"));
        Assert.True(m.Transfer(m.Local, [Row(m.Local, "f")]));
        await m.Transfers.Queue!.WaitUntilIdleAsync();
        Assert.Equal("x", TestServer.Shell($"cat {m.Remote.Path}/f"));
    });

    [Fact]
    public Task Rights_are_not_changed_through_a_link_that_took_the_place_of_a_file() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path} && touch f victim && chmod 644 f victim");
        await m.Remote.RefreshAsync();
        var row = Row(m.Remote, "f");
        _dialogs.OnProperties = _ => { TestServer.Shell($"cd {m.Remote.Path} && rm f && ln -s victim f"); return Convert.ToInt32("777", 8); };
        await m.PropertiesAsync(m.Remote, [row]);
        Assert.Equal("644", TestServer.Shell($"stat -c %a {m.Remote.Path}/victim"));
        Assert.Contains("no longer what the list shows", Assert.Single(_dialogs.Errors));
    });

    [Fact]
    public Task A_folder_that_appears_behind_a_question_is_not_the_one_that_changes() => WithAsync(async (m, remover) =>
    {
        TestServer.Shell($"cd {m.Remote.Path} && mkdir other && printf a > f && printf b > other/f");
        await m.Remote.RefreshAsync();
        var (start, row) = (m.Remote.Path, Row(m.Remote, "f"));
        // The dialog is open while a slow folder arrives: a nested message loop, as in the real dialog.
        string Answer(string text)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var _ = GoAsync();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            return text;
            async Task GoAsync() { await m.Remote.GoAsync(start + "/other"); frame.Continue = false; }
        }
        _dialogs.OnText = _ => Answer("g");
        await m.RenameAsync(m.Remote, row);
        Assert.Equal("f g other", TestServer.Shell($"cd {start} && echo $(ls other) $(ls)"));
        await m.Remote.GoAsync(start);
        _dialogs.OnText = _ => Answer("made");
        await m.NewFolderAsync(m.Remote);
        await m.Remote.GoAsync(start);
        _dialogs.OnProperties = _ => { Answer(""); return Convert.ToInt32("600", 8); };
        TestServer.Shell($"printf c > {start}/f");
        await m.Remote.RefreshAsync();
        await m.PropertiesAsync(m.Remote, [Row(m.Remote, "f")]);
        Assert.Equal("made 600 644", TestServer.Shell($"cd {start} && echo $(ls -d made other/made 2>/dev/null) $(stat -c %a f other/f)"));
        await m.Remote.GoAsync(start);
        _dialogs.OnConfirm = _ => { Answer(""); return true; };
        m.Transfer(m.Remote, [Row(m.Remote, "f")], move: true);
        await IdleAsync(m);
        Assert.Equal("c", File.ReadAllText(Path.Combine(m.Local.Path, "f")));
        Assert.Equal("b", TestServer.Shell($"cat {start}/other/f"));
    });

    [Fact]
    public Task Deleting_asks_says_what_is_lost_and_does_not_follow_links() => WithAsync(async (m, remover) =>
    {
        TestServer.Shell($"cd {m.Remote.Path} && mkdir -p d/in keep && touch d/in/x keep/k && ln -s ../keep d/link");
        await m.Remote.RefreshAsync();
        _dialogs.OnConfirm = _ => false;
        await m.DeleteAsync(m.Remote, [Row(m.Remote, "d")]);
        Assert.Contains("cannot be undone", _dialogs.Said.Last());
        Assert.DoesNotContain("Other users", _dialogs.Said.Last());
        Assert.EndsWith("|Delete|True", _dialogs.Said.Last());
        Assert.Equal("d keep", TestServer.Shell($"cd {m.Remote.Path} && echo $(ls)"));
        TestServer.Shell($"chmod 777 {m.Remote.Path}");
        _dialogs.OnConfirm = _ => true;
        await m.DeleteAsync(m.Remote, [Row(m.Remote, "..") , Row(m.Remote, "d")]);
        Assert.Contains("Other users of the server", _dialogs.Said.Last());
        Assert.Equal("keep k", TestServer.Shell($"cd {m.Remote.Path} && echo $(ls) $(ls keep)"));

        File.WriteAllText(Path.Combine(m.Local.Path, "l"), "");
        await m.Local.RefreshAsync();
        await m.DeleteAsync(m.Local, [Row(m.Local, "l")]);
        Assert.Contains("Recycle Bin", _dialogs.Said.Last());
        Assert.Equal([Path.Combine(m.Local.Path, "l")], remover.Removed);
        await m.DeleteAsync(m.Local, [Row(m.Local, "..")]);   // Nothing to delete, so nothing is asked.
        Assert.Equal(3, _dialogs.Said.Count);
    });

    /// <summary>In a jail of its own in the container, a server that shows the user one folder as "/".</summary>
    [Fact]
    public async Task A_folder_directly_below_the_root_goes_only_after_its_full_path_was_shown()
    {
        var jail = OtpServer.NewJail("mkdir -p data/in n1 n2 n3 n4 n5 n6 n7 n8 n9 && touch data/in/x");
        try
        {
            await WithAsync(async (m, _) =>
            {
                Directory.CreateDirectory(L("jail"));
                Assert.True(await m.ConnectAsync(new() { Name = "Jail", Host = TestServer.Host, Port = OtpServer.Port, Username = jail, Auth = SiteAuth.KeyFile, KeyPath = TestServer.Key("id_ed25519"), LocalDirectory = L("jail") }, null, false), string.Join(" / ", _dialogs.Errors));
                Assert.Equal("/", m.Remote.Path);
                _dialogs.OnConfirm = _ => false;
                await m.DeleteAsync(m.Remote, [Row(m.Remote, "data")]);
                Assert.Contains("the top of the server:\n/data\n", _dialogs.Said.Last());
                Assert.Contains(m.Remote.Rows, r => r.Name == "data");
                _dialogs.OnConfirm = _ => true;
                await m.DeleteAsync(m.Remote, [Row(m.Remote, "data")]);
                Assert.Empty(_dialogs.Errors);
                Assert.DoesNotContain(m.Remote.Rows, r => r.Name == "data");

                // Nine do not fit into the question, so none of them goes.
                var nine = m.Remote.Rows.Where(r => r.Name.StartsWith('n')).ToList();
                Assert.Equal(9, nine.Count);
                await m.DeleteAsync(m.Remote, nine);
                Assert.DoesNotContain("/n1", _dialogs.Said.Last());
                Assert.Contains("no more than 8 at once", Assert.Single(_dialogs.Errors));
                Assert.Equal(9, m.Remote.Rows.Count(r => r.Name.StartsWith('n')));
            }, connect: false);
        }
        finally { OtpServer.RemoveJail(jail); }
    }

    [Fact]
    public Task What_cannot_be_deleted_is_reported() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path} && mkdir locked && touch locked/x && chmod 555 locked");
        await m.Remote.RefreshAsync();
        _dialogs.OnConfirm = _ => true;
        await m.DeleteAsync(m.Remote, [Row(m.Remote, "locked")]);
        Assert.StartsWith("Not everything was deleted", Assert.Single(_dialogs.Errors));
        TestServer.Shell($"chmod 755 {m.Remote.Path}/locked");
    });

    [Fact]
    public Task A_wrong_password_is_asked_again_and_the_right_one_can_be_saved() => WithAsync(async (m, _) =>
    {
        var site = new Site { Name = "Saved", Host = TestServer.Host, Port = TestServer.Port, Username = TestServer.User, Auth = SiteAuth.Password };
        m.Profile.Sites.Add(site, "wrong");
        _dialogs.OnSecret = r => { _dialogs.OnSecret = _ => null; return ("also wrong", true); };
        Assert.False(await m.ConnectAsync(site, null, true));
        Assert.Equal("wrong", m.Profile.Sites.Secret(site));   // A password that failed is not saved.
        var reasons = new List<string?>();
        _dialogs.OnSecret = r => { reasons.Add(r); return reasons.Count == 1 ? ("also wrong", true) : (TestServer.Password, true); };
        Assert.True(await m.ConnectAsync(site, null, true));
        Assert.Equal(2, reasons.Count);
        Assert.All(reasons, Assert.NotNull);
        Assert.Equal(TestServer.Password, m.Profile.Sites.Secret(site));   // Only the one that worked.
        Assert.Equal("/home/tester", m.Remote.Path);
        await m.DisconnectAsync();
        _dialogs.OnSecret = _ => null;
        Assert.False(await m.ConnectAsync(site with { Id = Guid.NewGuid() }, null, false));
        Assert.False(m.IsConnecting);
        Assert.Equal("MacSCP", m.WindowTitle);
    }, connect: false);

    [Fact]
    public Task A_failed_login_says_why_and_keeps_the_present_connection() => WithAsync(async (m, _) =>
    {
        var path = m.Remote.Path;
        Assert.False(await m.ConnectAsync(new Site { Name = "x", Host = "127.0.0.1", Port = 1, Username = "u", Auth = SiteAuth.Password }, "p", false));
        Assert.Contains("Cannot connect to 127.0.0.1", Assert.Single(_dialogs.Errors));
        Assert.True(m.IsConnected);
        Assert.True(await m.Remote.RefreshAsync());
        Assert.Equal(path, m.Remote.Path);
    });

    [Fact]
    public Task A_start_folder_that_is_gone_leads_home_and_is_reported() => WithAsync((m, _) =>
    {
        Assert.Equal("/home/tester", m.Remote.Path);
        Assert.Contains("/nowhere", m.Remote.Error);
        return Task.CompletedTask;
    }, s => s with { RemoteDirectory = "/nowhere" });

    [Fact]
    public Task A_refused_host_key_connects_to_nothing() => WithAsync(async (m, _) =>
    {
        _dialogs.HostKey = HostKeyDecision.Reject;
        Assert.False(await m.ConnectAsync(new Site { Name = "x", Host = TestServer.Host, Port = TestServer.Port, Username = TestServer.User, Auth = SiteAuth.Password }, TestServer.Password, false));
        Assert.False(m.IsConnected);
        Assert.Single(_dialogs.Errors);
        Assert.False(File.Exists(m.Profile.KnownHosts));
    }, connect: false);

    [Fact]
    public async Task A_lost_connection_is_shown_and_reconnecting_returns_to_the_folder()
    {
        using var proxy = new CuttableProxy();
        await WithAsync(async (m, _) =>
        {
            var path = m.Remote.Path;
            proxy.Cut();
            Assert.False(await m.Remote.RefreshAsync());
            Assert.True(m.IsLost);
            Assert.NotNull(m.Remote.Error);
            Assert.True(await m.ReconnectAsync());
            Assert.False(m.IsLost);
            Assert.Equal(path, m.Remote.Path);
            Assert.Null(m.Remote.Error);
        }, s => s with { Port = proxy.Port });
    }

    [Fact]
    public Task Leaving_with_a_paused_transfer_asks_first_but_not_with_a_failed_one() => WithAsync(async (m, _) =>
    {
        _dialogs.OnConfirm = _ => false;
        var file = Path.Combine(m.Local.Path, "gone");
        File.WriteAllText(file, "");
        await m.Local.RefreshAsync();
        File.Delete(file);
        m.Transfer(m.Local, [Row(m.Local, "gone")]);
        await IdleAsync(m);
        Assert.Equal(TransferState.Failed, m.Transfers.Rows[0].Job.State);
        Assert.True(m.ConfirmLeaving("Quit"));
        using (var big = File.Create(Path.Combine(m.Local.Path, "big"))) big.SetLength(200_000_000);
        await m.Local.RefreshAsync();
        m.Transfer(m.Local, [Row(m.Local, "big")]);
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 2, "the second transfer");
        m.Transfers.Pause([m.Transfers.Rows[1]]);
        await Ui.UntilAsync(() => m.Transfers.Rows[1].Job.State == TransferState.Paused, "the pause");
        Assert.False(m.ConfirmLeaving("Quit"));
        Assert.StartsWith("Transfers are not finished|", Assert.Single(_dialogs.Said));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_disconnect_ends_a_connection_that_is_still_being_made(bool again) => WithAsync(async (m, _) =>
    {
        var site = new Site { Name = "x", Host = TestServer.Host, Port = TestServer.Port, Username = TestServer.User, Auth = SiteAuth.Password };
        if (again) Assert.True(await m.ConnectAsync(site, TestServer.Password, false));
        var connecting = again ? m.ReconnectAsync() : m.ConnectAsync(site, TestServer.Password, false);
        Assert.False(connecting.IsCompleted);
        await m.DisconnectAsync();
        Assert.False(await connecting);
        Assert.False(m.IsConnected || m.IsConnecting || m.Remote.HasSource);
        Assert.Null(m.Transfers.Queue);
        Assert.Equal(("MacSCP", m.Local), (m.WindowTitle, m.Active));
        Assert.Empty(_dialogs.Errors);   // The user wanted this.
        Assert.True(await m.ConnectAsync(site, TestServer.Password, false));
    }, connect: false);

    [Fact]
    public Task Leaving_with_running_transfers_asks_first() => WithAsync(async (m, _) =>
    {
        Assert.True(m.ConfirmLeaving("Quit"));   // Nothing runs, so nothing is asked.
        File.WriteAllText(Path.Combine(m.Local.Path, "q"), "1");
        TestServer.Shell($"printf 2 > {m.Remote.Path}/q");
        await m.Local.RefreshAsync();
        var open = new TaskCompletionSource();
        _dialogs.OnConflict = _ => { open.Task.Wait(); return new(ConflictAction.Skip); };
        m.Transfer(m.Local, [Row(m.Local, "q")]);
        await Ui.UntilAsync(() => m.Transfers.Summary.Contains("running"), "the job to start");
        _dialogs.OnConfirm = _ => false;
        Assert.False(m.ConfirmLeaving("Quit"));
        Assert.EndsWith("|Quit|True", _dialogs.Said.Last());
        open.SetResult();
        await IdleAsync(m);
        await m.DisconnectAsync();
        Assert.False(m.IsConnected);
        Assert.False(m.Remote.HasSource);
        Assert.Equal(m.Local, m.Active);
        Assert.False(m.Transfer(m.Local, [Row(m.Local, "q")]));
    });
}
