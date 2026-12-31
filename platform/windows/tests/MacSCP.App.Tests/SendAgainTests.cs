using System.IO;
using MacSCP.App.Models;
using MacSCP.Core;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;
using MacSCP.Core.Tests;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

/// <summary>
/// "Send again" at the moments it is easy to lose: the queue is ahead of the screen. The news of the queue is held back here until
/// the test lets it through, and each login waits for the test, so the order of events is always the same.
/// </summary>
public sealed class SendAgainTests(TestServer server) : EditTestBase(server), IClassFixture<TestServer>
{
    private sealed class HeldNews : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Call, object? State)> _held = new();
        public override void Post(SendOrPostCallback d, object? state) { lock (_held) _held.Enqueue((d, state)); }
        public void LetThrough() { while (true) { (SendOrPostCallback Call, object? State) next; lock (_held) if (!_held.TryDequeue(out next)) return; next.Call(next.State); } }
    }

    /// <summary>The edits of one connection, with a queue of one worker and no retries.</summary>
    private sealed class Desk(EditsModel edits, TransfersModel transfers, TransferQueue queue, HeldNews news)
    {
        public TaskCompletionSource Login = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Logins;
        public List<SftpSession> Sessions { get; } = [];
        public EditsModel Edits => edits;
        public TransferQueue Queue => queue;
        public TransfersModel Transfers => transfers;
        public void LetNewsThrough() => news.LetThrough();
        /// <summary>The login that is waited for is refused, and the next one waits again.</summary>
        public void Refuse() { var old = Login; Login = new(TaskCreationOptions.RunContinuationsAsynchronously); old.SetException(new MacScpException(ErrorKind.ConnectionFailed, "Cannot connect")); }
        public Task QueueAsync(Guid job, TransferState state) => Ui.UntilAsync(() => queue.Find(job)?.State == state, $"{state} in the queue");
        public Task LoginsAsync(int count) => Ui.UntilAsync(() => Volatile.Read(ref Logins) == count, $"login {count}, not {Logins}");
        public async Task ShowsAsync(EditRow row, string state)
        {
            try { await Ui.UntilAsync(() => { news.LetThrough(); return row.State.StartsWith(state); }, $"\"{state}\""); }
            catch (Xunit.Sdk.XunitException x) { Assert.Fail($"{x.Message}. At the end it says \"{row.State}\""); }
        }
    }

    private Task WithDeskAsync(string[] files, Func<Desk, EditRow[], Task> test) => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path}; for f in {string.Join(' ', files)}; do printf one > $f; done");
        await m.Remote.RefreshAsync();
        m.Profile.SaveState(new() { Editor = Notepad });
        var source = (RemoteSource)m.Remote.Source!;
        var news = new HeldNews();
        var transfers = new TransfersModel(news);
        Desk? desk = null;
        await using var queue = new TransferQueue(async ct =>
        {
            Interlocked.Increment(ref desk!.Logins);
            await desk.Login.Task.WaitAsync(ct);
            var session = new SftpSession(source.Session.Settings);
            await session.ConnectAsync(ct);
            lock (desk.Sessions) desk.Sessions.Add(session);
            return session;
        }, maxConcurrent: 1, maxRetries: 0);
        var edits = new EditsModel(m.Profile, _dialogs, transfers, (_, _) => { }) { Pause = TimeSpan.FromMilliseconds(20) };
        transfers.Ended += edits.Ended;
        transfers.Attach(queue);
        desk = new(edits, transfers, queue, news);
        desk.Login.SetResult();
        try
        {
            foreach (var f in files) await edits.EditThereAsync(source, m.Remote.Path, Row(m.Remote, f), false);
            var rows = edits.Rows.ToArray();
            foreach (var r in rows) await desk.ShowsAsync(r, "Open.");
            // The worker closes its session when it finds nothing to do. Until then it would send without a login.
            await Ui.UntilAsync(() => desk.Sessions.All(s => !s.IsConnected), "the worker to rest");
            desk.Login = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref desk.Logins, 0);
            await test(desk, rows);
        }
        finally { edits.End([.. edits.Rows]); }
    });

    private static async Task<Guid> SaveAndStartAsync(Desk d, EditRow row, string text)
    {
        Save(row, text);
        await Ui.UntilAsync(() => row.State == "Saving to the server", "the save to be seen");
        return row.Job!.Value;
    }

    [Fact]
    public Task Counts_when_the_try_has_failed_and_the_screen_does_not_know_yet() => WithDeskAsync(["a"], async (d, rows) =>
    {
        var job = await SaveAndStartAsync(d, rows[0], "two");
        await d.LoginsAsync(1);
        d.Refuse();
        await d.QueueAsync(job, TransferState.Failed);
        Assert.Equal("Saving to the server", rows[0].State);
        d.Edits.SendAgain(rows[0]);
        d.Login.SetResult();
        await d.ShowsAsync(rows[0], "Saved to the server at");
        Assert.Equal("two", Cat(rows[0].RemotePath));
    });

    [Fact]
    public Task Counts_when_the_running_try_fails_after_it() => WithDeskAsync(["a"], async (d, rows) =>
    {
        var job = await SaveAndStartAsync(d, rows[0], "two");
        await d.LoginsAsync(1);
        d.Edits.SendAgain(rows[0]);
        d.Refuse();
        await d.QueueAsync(job, TransferState.Failed);
        d.Login.SetResult();
        await d.ShowsAsync(rows[0], "Saved to the server at");
        // Sent once more, not for ever.
        Assert.Equal(2, d.Queue.Snapshot().Count(j => j.Request.Direction == TransferDirection.Upload));
        Assert.Null(rows[0].File.Check()); Assert.Null(rows[0].File.Check());
    });

    [Fact]
    public Task Counts_when_the_queue_puts_the_waiting_save_aside_after_it() => WithDeskAsync(["a", "b"], async (d, rows) =>
    {
        await SaveAndStartAsync(d, rows[0], "two");
        await d.LoginsAsync(1);
        var job = await SaveAndStartAsync(d, rows[1], "two");
        d.Edits.SendAgain(rows[1]);   // It has not had its turn yet.
        d.Refuse();
        await d.QueueAsync(job, TransferState.Paused);
        d.Login.SetResult();
        await d.ShowsAsync(rows[1], "Saved to the server at");
        Assert.Equal("two", Cat(rows[1].RemotePath));
        Assert.StartsWith("Not saved to the server: Cannot connect", rows[0].State);
    });

    [Theory, InlineData(true), InlineData(false)]
    public Task Does_not_undo_a_later_cancel_or_pause(bool cancel) => WithDeskAsync(["a"], async (d, rows) =>
    {
        var job = await SaveAndStartAsync(d, rows[0], "two");
        await d.LoginsAsync(1);
        d.Edits.SendAgain(rows[0]);
        if (cancel) d.Queue.Cancel(job); else d.Queue.Pause(job);
        await d.QueueAsync(job, cancel ? TransferState.Cancelled : TransferState.Paused);
        await d.ShowsAsync(rows[0], cancel ? "Not saved to the server: cancelled" : "Not saved to the server: paused");
        Assert.Null(rows[0].File.Check()); Assert.Null(rows[0].File.Check());
        Assert.Equal(cancel ? TransferState.Cancelled : TransferState.Paused, d.Queue.Find(job)!.State);
        Assert.Equal(1, d.Logins);
        // And a new wish is heard.
        d.Login.SetResult();
        d.Edits.SendAgain(rows[0]);
        await d.ShowsAsync(rows[0], "Saved to the server at");
    });

    [Fact]
    public Task Counts_after_a_cancel_the_screen_does_not_know_yet() => WithDeskAsync(["a"], async (d, rows) =>
    {
        var job = await SaveAndStartAsync(d, rows[0], "two");
        await d.LoginsAsync(1);
        d.Queue.Cancel(job);
        await d.QueueAsync(job, TransferState.Cancelled);
        d.Edits.SendAgain(rows[0]);
        d.Login.SetResult();
        await d.ShowsAsync(rows[0], "Saved to the server at");
    });

    /// <summary>A login that is refused again and again can lock the account.</summary>
    [Fact]
    public Task A_save_while_the_upload_is_paused_is_one_try() => WithDeskAsync(["a"], async (d, rows) =>
    {
        var job = await SaveAndStartAsync(d, rows[0], "two");
        await d.LoginsAsync(1);
        d.Queue.Pause(job);
        await d.ShowsAsync(rows[0], "Not saved to the server: paused");
        Save(rows[0], "three!");
        await d.LoginsAsync(2);
        d.Refuse();
        await d.QueueAsync(job, TransferState.Failed);
        d.LetNewsThrough();
        Assert.StartsWith("Not saved to the server: Cannot connect", rows[0].State);
        Assert.Null(rows[0].File.Check()); Assert.Null(rows[0].File.Check());
        d.Login.SetResult();
        d.Edits.SendAgain(rows[0]);
        await d.ShowsAsync(rows[0], "Saved to the server at");
        Assert.Equal("three!", Cat(rows[0].RemotePath));
    });
}
