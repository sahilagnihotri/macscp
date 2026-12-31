using MacSCP.App.Models;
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
