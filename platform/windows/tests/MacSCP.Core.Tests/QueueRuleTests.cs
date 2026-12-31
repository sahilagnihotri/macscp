using MacSCP.Core.Transfers;

namespace MacSCP.Core.Tests;

public class QueueRuleTests
{
    [Theory]
    [InlineData("report.pdf", "report (2).pdf")]
    [InlineData("a.tar.gz", "a (2).tar.gz")]
    [InlineData("A.TAR.XZ", "A (2).TAR.XZ")]
    [InlineData("noext", "noext (2)")]
    [InlineData(".bashrc", ".bashrc (2)")]
    [InlineData(".tar.gz", ".tar (2).gz")]
    [InlineData("a.b.c", "a.b (2).c")]
    public void Keep_both_names(string name, string expected) => Assert.Equal(expected, ConflictNaming.Candidate(name, 2));

    [Fact]
    public async Task First_free_name()
    {
        Assert.Equal("a (4)", await ConflictNaming.UniqueNameAsync("a", n => Task.FromResult(n is "a (2)" or "a (3)")));
        await Expect.Error(ErrorKind.Local, () => ConflictNaming.UniqueNameAsync("a", _ => Task.FromResult(true)));
    }

    [Fact]
    public void Speed_follows_the_window_ignores_the_start_and_drops_to_zero()
    {
        var m = new SpeedMeter(3);
        m.Record(4_000_000_000, 0);
        Assert.Equal(0, m.BytesPerSecond(0));
        m.Record(4_000_000_100, 1);
        Assert.Equal(100, m.BytesPerSecond(1));
        Assert.Equal(TimeSpan.FromSeconds(5), m.Remaining(500, 1));
        for (int t = 2; t <= 10; t++) m.Record(4_000_000_100 + (t - 1) * 1000, t);
        Assert.Equal(1000, m.BytesPerSecond(10));
        Assert.Equal(0, m.BytesPerSecond(13));
        Assert.Null(m.Remaining(500, 13));
        m.Record(1, 11);   // going backwards is ignored
        Assert.Equal(1000, m.BytesPerSecond(11));
        m.Reset();
        Assert.Equal(0, m.BytesPerSecond(11));
    }

    [Fact]
    public void State_machine()
    {
        var allowed = new HashSet<(TransferState, TransferState)>
        {
            (TransferState.Queued, TransferState.Running), (TransferState.Queued, TransferState.Paused), (TransferState.Queued, TransferState.Cancelled),
            (TransferState.Running, TransferState.Queued), (TransferState.Running, TransferState.WaitingForDecision), (TransferState.Running, TransferState.Paused),
            (TransferState.Running, TransferState.Done), (TransferState.Running, TransferState.Skipped), (TransferState.Running, TransferState.Cancelled), (TransferState.Running, TransferState.Failed),
            (TransferState.WaitingForDecision, TransferState.Running), (TransferState.WaitingForDecision, TransferState.Skipped), (TransferState.WaitingForDecision, TransferState.Cancelled),
            (TransferState.Paused, TransferState.Queued), (TransferState.Paused, TransferState.Cancelled), (TransferState.Failed, TransferState.Queued), (TransferState.Failed, TransferState.Cancelled),
            (TransferState.Cancelled, TransferState.Queued),
        };
        foreach (var a in Enum.GetValues<TransferState>())
            foreach (var b in Enum.GetValues<TransferState>())
                Assert.True(allowed.Contains((a, b)) == a.CanMoveTo(b), $"{a} to {b}");
    }

    [Theory]
    [InlineData(ErrorKind.ConnectionFailed, true)] [InlineData(ErrorKind.HandshakeFailed, true)] [InlineData(ErrorKind.Ssh, true)]
    [InlineData(ErrorKind.AuthenticationFailed, false)] [InlineData(ErrorKind.HostKeyChanged, false)] [InlineData(ErrorKind.HostKeyRejected, false)]
    [InlineData(ErrorKind.PermissionDenied, false)] [InlineData(ErrorKind.Local, false)] [InlineData(ErrorKind.Sftp, false)]
    public void Only_network_trouble_is_retried(ErrorKind kind, bool retry) => Assert.Equal(retry, TransferQueue.IsRetryable(new MacScpException(kind, "")));
}
