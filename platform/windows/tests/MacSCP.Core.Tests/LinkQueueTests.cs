using MacSCP.Core.Files;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Tests;

/// <summary>A link where the new file goes.</summary>
public sealed class LinkQueueTests(TestServer server) : QueueTestBase(server), IClassFixture<TestServer>
{
    [Fact]
    public async Task An_answer_for_the_rest_about_a_file_is_none_about_links()
    {
        File.WriteAllText(L("new"), "new"); Remote("goal2", "goal");
        foreach (var n in new[] { "p1", "p2", "p3" }) Remote(n, "old");
        TestServer.Shell($"cd {server.Remote} && for l in l1 l2 l3; do ln -s {_id}-goal2 {_id}-$l; done");
        string Now(params string[] names) => string.Join(' ', names.Select(n => TestServer.Shell($"[ -L {R(n)} ] && echo link || cat {R(n)}")));
        TransferRequest To(string n) => Up(L("new"), R(n));
        var resolver = new Resolver((i, _) => Task.FromResult(new ConflictDecision(i.DestinationIsLink ? ConflictAction.Skip : ConflictAction.Overwrite, ApplyToAll: true)));
        await using var q = Queue(resolver, workers: 1);
        q.Enqueue(To("p1"), To("l1"), To("p2"), To("l2"));
        await Settle(q);
        Assert.Equal([_id + "-p1", _id + "-l1"], resolver.Asked.Select(i => i.Name));
        Assert.Equal("new link new link", Now("p1", "l1", "p2", "l2"));

        // The other way round, and then "cancel", which means everything until somebody tries again.
        var answers = new Queue<ConflictAction>([ConflictAction.Overwrite, ConflictAction.Skip, ConflictAction.Cancel, ConflictAction.Skip, ConflictAction.Overwrite]);
        var second = new Resolver((_, _) => Task.FromResult(new ConflictDecision(answers.Dequeue(), ApplyToAll: true)));
        await using var r = Queue(second, workers: 1);
        r.Enqueue(To("l1"), To("p3"), To("l2"));
        await Settle(r);
        Assert.Equal([_id + "-l1", _id + "-p3"], second.Asked.Select(i => i.Name));
        Assert.Equal("new old new goal", Now("l1", "p3", "l2", "goal2"));
        var ids = r.Enqueue(To("l3"), To("p3"));
        await Settle(r);
        Assert.All(ids, id => Assert.Equal(TransferState.Cancelled, r.Find(id)!.State));
        foreach (var id in ids) { r.Retry(id); await Settle(r); }
        Assert.Equal(5, second.Asked.Count);
        Assert.Equal("link new", Now("l3", "p3"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replace_removes_only_a_link_to_a_folder_of_this_PC(bool dangling)
    {
        Remote("from", "new");
        Directory.CreateDirectory(L("aim")); File.WriteAllText(L(@"aim\keep"), "keep");
        Junction.Create(L("to"), L("aim"));
        if (dangling) Directory.Move(L("aim"), L("moved"));
        var resolver = new Resolver(ConflictAction.Overwrite);
        await using var q = Queue(resolver, workers: 1);
        var id = q.Enqueue(Down(R("from"), L("to")))[0];
        await Settle(q);
        Assert.Equal((TransferState.Done, null), (q.Find(id)!.State, q.Find(id)!.Reason));
        Assert.True(Assert.Single(resolver.Asked).DestinationIsLink);
        Assert.Equal("new", File.ReadAllText(L("to")));
        Assert.Equal("keep", Assert.Single(Directory.GetFiles(L(dangling ? "moved" : "aim")).Select(File.ReadAllText)));
    }

    [Fact]
    public async Task A_folder_that_took_the_place_of_the_link_stays()
    {
        TestServer.Shell($"head -c 20000000 /dev/zero > {R("from")}");
        Directory.CreateDirectory(L("aim")); File.WriteAllText(L(@"aim\keep"), "keep");
        Junction.Create(L("to"), L("aim"));
        bool swapped = false;
        // Straight to the session: nobody asks again, so its own check is the only one.
        await Assert.ThrowsAsync<MacSCP.Core.MacScpException>(() => server.Session.DownloadAsync(R("from"), L("to"), overwrite: true, progress: (at, _) =>
        {
            if (swapped || at == 0) return;
            swapped = true;
            Directory.Delete(L("to"), recursive: false); Directory.CreateDirectory(L("to"));
        }));
        Assert.True(swapped);
        Assert.True(Directory.Exists(L("to")));   // Even an empty one.
        Assert.Equal("keep", File.ReadAllText(L(@"aim\keep")));
    }

    [Theory]
    [InlineData(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\", true)]
    [InlineData(@"\??\volume{00000000-0000-0000-0000-000000000000}\", true)]
    [InlineData(@"C:\Volumes\a", false)]
    public void A_mounted_drive_is_no_link_to_a_folder(string target, bool drive) => Assert.Equal(drive, MacSCP.Core.Sftp.SftpSession.IsDrive(target));

    [Fact]
    public async Task A_link_that_took_the_place_of_the_agreed_file_is_asked_about()
    {
        // The link has the size and the time of the file, so only its kind tells them apart.
        File.WriteAllText(L("as"), "new"); Remote("aim", "x");
        TestServer.Shell($"cd {server.Remote} && ln -s {_id}-aim {_id}-as && touch -h -d '2020-01-01 00:00:00' {_id}-as");
        var link = (await server.Session.FindAsync(R("as")))!;
        var resolver = new Resolver(ConflictAction.Skip);
        await using var q = Queue(resolver, workers: 1);
        q.Enqueue(Up(L("as"), R("as")) with { Replaces = FileStamp.Of(link) });
        await Settle(q);
        Assert.True(Assert.Single(resolver.Asked).DestinationIsLink);
        Assert.Equal("symbolic link", TestServer.Shell($"stat -c %F {R("as")}"));

        // And while the new file is on its way.
        File.WriteAllBytes(L("big"), TestServer.Bytes(20_000_000)); Remote("big", new string('o', (int)link.Size));
        TestServer.Shell($"touch -d '2020-01-01 00:00:00' {R("big")}");
        bool swapped = false;
        var again = new Resolver((i, _) => Task.FromResult(new ConflictDecision(i.DestinationIsLink ? ConflictAction.Skip : ConflictAction.Overwrite)));
        await using var r = Queue(again, workers: 1);
        r.Changed += (_, j) => { if (!swapped && j.BytesDone > 0) { swapped = true; TestServer.Shell($"cd {server.Remote} && rm {_id}-big && mv {_id}-as {_id}-big"); } };
        r.Enqueue(Up(L("big"), R("big")));
        await Settle(r);
        Assert.Equal([false, true], again.Asked.Select(i => i.DestinationIsLink));
        Assert.Equal("symbolic link", TestServer.Shell($"stat -c %F {R("big")}"));
    }
}
