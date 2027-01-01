using MacSCP.App.Models;
using MacSCP.Core;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

/// <summary>The list of transfers without a server.</summary>
public sealed class TransfersTests
{
    private static TransferRequest Down(int i) => new(TransferDirection.Download, @"C:\none\" + i, "/none/" + i);

    [Fact]
    public Task The_summary_follows_every_change_and_rows_go_from_anywhere_in_the_list() => Ui.RunAsync(async () =>
    {
        var gate = new TaskCompletionSource();
        var m = new TransfersModel(SynchronizationContext.Current!);
        await using var q = new TransferQueue(async ct => { await gate.Task.WaitAsync(ct); throw new MacScpException(ErrorKind.AuthenticationFailed, "no"); }, maxConcurrent: 1);
        m.Attach(q);
        var ids = q.Enqueue(Enumerable.Range(0, 8).Select(Down));
        Task Says(string summary, string brief) => Ui.UntilAsync(() => (m.Summary, m.Short) == (summary, brief), $"{summary}, not {m.Summary}, {m.Short}");
        await Says("1 running, 7 waiting", "8 to go");
        Assert.False(m.HasFinished);
        q.Pause(ids[1]); q.Pause(ids[2]); q.Cancel(ids[3]); q.Cancel(ids[5]); q.Cancel(ids[7]);
        await Says("1 running, 2 waiting, 2 paused", "3 to go");
        Assert.True(m.HasFinished);
        m.ClearFinished();
        await Ui.UntilAsync(() => m.Rows.Count == 5, "the cancelled ones to go");
        Assert.Equal(["0", "1", "2", "4", "6"], m.Rows.Select(r => r.Name));
        Assert.False(m.HasFinished);
        gate.SetResult();   // Without a login the first one fails, and the others wait for the user.
        await Says("4 paused, 1 failed", "1 failed");
        q.Cancel(ids[0]); q.Remove(ids[0]);
        await Says("4 paused", "");
        m.Attach(null);
        Assert.Equal(("No transfers", false, 0), (m.Summary, m.HasFinished, m.Rows.Count));
    });
}
