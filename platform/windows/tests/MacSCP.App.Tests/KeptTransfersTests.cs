using MacSCP.App.Models;
using MacSCP.Core.Sftp;
using MacSCP.Core.Sites;
using MacSCP.Core.Tests;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

/// <summary>Unfinished transfers after the next login, on the model.</summary>
public sealed class KeptTransfersTests(TestServer server) : MainTestBase(server), IClassFixture<TestServer>
{
    private static Task PausedAsync(MainModel m, int row) => Ui.UntilAsync(() => m.Transfers.Rows.Count > row && m.Transfers.Rows[row].Job.State == TransferState.Paused, "the pause");

    [Fact]
    public Task They_come_back_paused_after_the_next_login_and_go_on_when_the_user_says_so() => WithAsync(async (m, remover) =>
    {
        var site = m.Site!;
        var file = Path.Combine(m.Local.Path, "big");
        using (var big = File.Create(file)) big.SetLength(200_000_000);
        await m.Local.RefreshAsync();
        _dialogs.OnConfirm = _ => true;
        Assert.True(m.Transfer(m.Local, [Row(m.Local, "big")], move: true));
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 1, "the row");
        m.Transfers.Pause(m.Transfers.Rows);
        await PausedAsync(m, 0);
        Assert.True(m.ConfirmLeaving("Quit"));
        Assert.Contains("|They stop now. What has arrived so far is kept, and after the next login to the same server they are in the list again, paused.|", _dialogs.Said.Last());
        // A copy of an edited file is looked after elsewhere.
        m.Transfers.Queue!.Enqueue(new TransferRequest(TransferDirection.Upload, Path.Combine(m.Profile.EditRoot, "x", "gone"), m.Remote.Path + "/gone"));
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 2 && m.Transfers.Rows[1].Job.State == TransferState.Failed, "the failure");
        await m.DisconnectAsync();
        Assert.Empty(m.Transfers.Rows);
        Assert.DoesNotContain(TestServer.Password, File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(m.Profile.Folder, "transfers")))));

        Assert.True(await m.ConnectAsync(site with { Name = "Other name" }, TestServer.Password, false));
        await PausedAsync(m, 0);
        var row = Assert.Single(m.Transfers.Rows);
        Assert.Matches("^Move paused at [0-9]+% since last time. Going on deletes the original after the copy$", row.State);
        Assert.False(row.IsProblem);
        int asked = _dialogs.Said.Count;
        Assert.True(m.ConfirmLeaving("Quit"));   // Nobody has touched it, and it is kept again. So this is no question.
        Assert.False(MainModel.MustAsk([m]));
        Assert.Equal(asked, _dialogs.Said.Count);
        Assert.Empty(remover.Removed);

        m.Transfers.Continue(m.Transfers.Rows);
        await Ui.UntilAsync(() => row.Job.State == TransferState.Done, "the transfer", 240);
        Assert.Equal([file], remover.Removed);
        Assert.Equal("200000000", TestServer.Shell($"stat -c %s {m.Remote.Path}/big"));
        await m.DisconnectAsync();
        Assert.Empty(Directory.GetFiles(Path.Combine(m.Profile.Folder, "transfers")));
    });

    [Fact]
    public Task A_damaged_list_is_told_and_what_cannot_be_kept_is_not_promised() => WithAsync(async (m, _) =>
    {
        var site = m.Site!;
        await m.DisconnectAsync();
        var folder = Path.Combine(m.Profile.Folder, "transfers");
        var list = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".json");
        Directory.CreateDirectory(folder);
        File.WriteAllText(list, "{");
        Assert.True(await m.ConnectAsync(site, TestServer.Password, false));
        await Ui.UntilAsync(() => _dialogs.Errors.Count == 1, "the message");
        Assert.StartsWith("Some unfinished transfers are lost: ", _dialogs.Errors[0]);
        Assert.EndsWith(Path.ChangeExtension(list, ".damaged"), _dialogs.Errors[0]);

        await m.DisconnectAsync();
        Directory.Delete(folder, true);
        File.WriteAllText(folder, "in the way");
        Assert.True(await m.ConnectAsync(site, TestServer.Password, false));
        using (var big = File.Create(Path.Combine(m.Local.Path, "big"))) big.SetLength(200_000_000);
        await m.Local.RefreshAsync();
        m.Transfer(m.Local, [Row(m.Local, "big")]);
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 1, "the row");
        m.Transfers.Pause(m.Transfers.Rows);
        await PausedAsync(m, 0);
        _dialogs.OnConfirm = _ => false;
        Assert.False(m.ConfirmLeaving("Quit"));
        Assert.Contains("starting the same transfer again continues from there.", _dialogs.Said.Last());
        Assert.Single(_dialogs.Errors);
    });
}

/// <summary>What the user is told about a list that is not kept as it was.</summary>
public sealed class KeptTransfersLimitTests(TestServer server) : MainTestBase(server), IClassFixture<TestServer>
{
    private static string Folder(MainModel m) => Path.Combine(m.Profile.Folder, "transfers");

    /// <summary>A transfer that waits, and nothing can write the list any more.</summary>
    private static async Task BreakListAsync(MainModel m)
    {
        await Ui.UntilAsync(() => Directory.Exists(Folder(m)) && Directory.GetFiles(Folder(m), "*.lock").Length == 1, "the lock");
        foreach (var f in Directory.GetFiles(Folder(m), "*.lock")) Directory.CreateDirectory(Path.ChangeExtension(f, ".tmp"));
        m.Transfers.Queue!.Enqueue(new TransferRequest(TransferDirection.Upload, Path.Combine(m.Local.Path, "missing"), m.Remote.Path + "/missing"));
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 1 && m.Transfers.Rows[0].Job.State == TransferState.Failed, "the failure");
    }

    [Fact]
    public Task Old_ones_and_too_many_are_told_after_the_login() => WithAsync(async (m, _) =>
    {
        var site = m.Site!;
        await BreakListAsync(m);
        foreach (var d in Directory.GetDirectories(Folder(m), "*.tmp")) Directory.Delete(d);
        await m.DisconnectAsync();
        Assert.Empty(_dialogs.Errors);
        var file = Assert.Single(Directory.GetFiles(Folder(m), "*.json"));
        var list = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        list["jobs"]![0]!["since"] = DateTimeOffset.UtcNow.AddDays(-31).ToString("O");
        list["leftOut"] = 1200;
        File.WriteAllText(file, list.ToJsonString());
        Assert.True(await m.ConnectAsync(site, TestServer.Password, false));
        await Ui.UntilAsync(() => _dialogs.Errors.Count == 1, "the message");
        Assert.Equal($"Some unfinished transfers are no longer in the list: 1 transfer waited for more than 30 days.\n{1200:N0} transfers did not fit, because the list keeps {50_000:N0} at most.\n\nNo file was deleted. Starting the same transfer again continues from where it stopped.", _dialogs.Errors[0]);
        Assert.Empty(m.Transfers.Rows);
    });

    [Fact]
    public Task A_question_does_not_promise_more_than_the_list_holds() => WithAsync(async (m, _) =>
    {
        // The server of this test answers, but nothing starts: all of them are paused before.
        var jobs = Enumerable.Range(0, KeptTransfers.Limit + 1).Select(i => new TransferRequest(TransferDirection.Upload, Path.Combine(m.Local.Path, "missing" + i), m.Remote.Path + "/missing" + i)).ToList();
        var ids = m.Transfers.Queue!.Enqueue(jobs);
        foreach (var id in ids.Reverse()) m.Transfers.Queue.Pause(id);
        _dialogs.OnConfirm = _ => false;
        await Ui.UntilAsync(() => m.Transfers.Queue.Snapshot().All(j => j.State is TransferState.Paused or TransferState.Failed), "the pause");
        Assert.False(m.ConfirmLeaving("Quit"));
        Assert.Contains($"the first {50_000:N0} are in the list again, paused. Starting the others again continues from there.", _dialogs.Said.Last());
        foreach (var id in ids) { m.Transfers.Queue.Cancel(id); m.Transfers.Queue.Remove(id); }
    });

    [Fact]
    public Task A_last_save_that_fails_is_told_once() => WithAsync(async (m, _) =>
    {
        await BreakListAsync(m);
        await m.DisconnectAsync();
        Assert.StartsWith("The list of unfinished transfers was not saved: After the next login it can be missing", Assert.Single(_dialogs.Errors));
        Assert.EndsWith(Folder(m), _dialogs.Errors[0]);
        await m.DisconnectAsync();
        Assert.Single(_dialogs.Errors);
    });

    [Fact]
    public Task Quitting_waits_until_the_user_has_read_it() => WindowTests.WithAsync(Directory.CreateDirectory(L("quit")).FullName, async (w, _, _) =>
    {
        var files = Directory.CreateDirectory(L("quit-files")).FullName;
        var m = w.Current.Model;
        m.Profile.Trusted[await KeyAsync()] = true;
        Assert.True(await m.ConnectAsync(new() { Name = "Test", Host = TestServer.Host, Port = TestServer.Port, Username = TestServer.User, Auth = SiteAuth.Password, LocalDirectory = files, RemoteDirectory = server.Remote }, TestServer.Password, false));
        await BreakListAsync(m);
        bool closed = false;
        w.Closed += (_, _) => closed = true;
        _ = w.Dispatcher.InvokeAsync(w.Close);
        System.Windows.Window? box = null;
        await Ui.UntilAsync(() => (box = System.Windows.Application.Current.Windows.OfType<System.Windows.Window>().FirstOrDefault(x => x != w && x.IsLoaded)) is not null, "the message");
        Assert.Contains(WindowTests.All<System.Windows.Controls.TextBlock>(box!), t => t.Text == "The list of unfinished transfers was not saved");
        await Task.Delay(9000);   // Longer than the window waits for its sessions.
        Assert.False(closed);
        Assert.True(box!.IsLoaded);
        box.Close();
        await Ui.UntilAsync(() => closed, "the window to close");
    });

    /// <summary>The key of the test server, so that no question about it comes up.</summary>
    private static async Task<HostKeyInfo> KeyAsync()
    {
        HostKeyInfo? key = null;
        await using var session = new SftpSession(new Site { Name = "Key", Host = TestServer.Host, Port = TestServer.Port, Username = TestServer.User, Auth = SiteAuth.Password }.ToConnection(TestServer.Password, new Keys(k => key = k)) with { KnownHostsPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")) });
        await session.ConnectAsync();
        return key!;
    }

    private sealed class Keys(Action<HostKeyInfo> seen) : IHostKeyPrompter
    {
        public Task<HostKeyDecision> DecideAsync(HostKeyInfo info, CancellationToken ct) { seen(info); return Task.FromResult(HostKeyDecision.TrustOnce); }
    }
}

/// <summary>The real program is ended by force during a transfer, and started again.</summary>
public sealed class KeptTransfersEndToEndTests(TestServer server) : IClassFixture<TestServer>
{
    [Fact]
    public async Task A_transfer_that_was_cut_off_is_in_the_list_after_the_next_login()
    {
        var files = Directory.CreateDirectory(Path.Combine(server.Local, "files")).FullName;
        var profile = Path.Combine(server.Local, "profile");
        File.WriteAllText(Path.Combine(files, "same.txt"), "from here");
        TestServer.Shell($"printf there > {server.Remote}/same.txt");
        string kept = Path.Combine(profile, "transfers");
        using (var app = new Driver(profile))
        {
            await LogInAsync(app, files);
            await app.ClickAsync("AnswerTrustonce");
            await app.SelectAsync("LocalList", "same.txt");
            await app.ClickAsync("KeyCopy");
            await app.FindAsync("AnswerReplace");   // In the middle of a job, and it stays there.
            await app.UntilAsync(() => Task.FromResult(Directory.Exists(kept) && Directory.GetFiles(kept, "*.json").Length == 1), "the list on the disk");
            await app.EndByForceAsync();
        }
        Assert.DoesNotContain(TestServer.Password, File.ReadAllText(Directory.GetFiles(kept, "*.json").Single()));
        using (var app = new Driver(profile))
        {
            await LogInAsync(app, files);
            await app.ClickAsync("AnswerTrustonce");
            await app.UntilAsync(async () => (await app.TextAsync("QueueSummary")) == "1 paused", "the transfer of the last time");
            Assert.Equal("there", TestServer.Shell($"cat {server.Remote}/same.txt"));
            await app.SelectAsync("Queue", "Upload same.txt, Paused at 0% since last time");
            app.Picture("transfers from last time");
            await app.ClickAsync("QueueContinue");
            await app.ClickAsync("AnswerReplace");   // Nobody had said yes to that.
            await app.UntilAsync(() => Task.FromResult(TestServer.Shell($"cat {server.Remote}/same.txt 2>/dev/null || true") == "from here"), "the upload");
            await app.UntilAsync(async () => (await app.TextAsync("QueueSummary")) == "All transfers finished", "the end");
            Assert.Equal(0, await app.QuitAsync());
        }
        Assert.Empty(Directory.GetFiles(kept));
    }

    private async Task LogInAsync(Driver app, string files)
    {
        foreach (var (id, text) in new[] { ("Host", TestServer.Host), ("Port", TestServer.Port.ToString()), ("Username", TestServer.User), ("Secret", TestServer.Password), ("RemoteDirectory", server.Remote), ("LocalDirectory", files) })
            await app.PutAsync(id, text);
        await app.ClickAsync("Login");
    }
}
