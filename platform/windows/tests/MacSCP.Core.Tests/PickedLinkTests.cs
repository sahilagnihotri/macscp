using MacSCP.Core.Files;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Tests;

/// <summary>A link that was picked by itself, and a folder that is copied onto a link.</summary>
public sealed class PickedLinkTests(TestServer server) : QueueTestBase(server), IClassFixture<TestServer>
{
    private readonly LocalSource _here = new(new PermanentRemover());
    private RemoteSource There => new(server.Session, "");

    private Task<PickedTransfer> Follow(TransferRequest r, string? folder = null) => PickedLink.FollowAsync(r, r.Direction == TransferDirection.Upload ? _here : There, folder);

    private async Task<string> RefusedAsync(TransferRequest r, string? folder = null)
    {
        var picked = await Follow(r, folder);
        Assert.Equal(r, picked.Request);   // Nothing of the target gets into a request that is refused.
        return Assert.IsType<string>(picked.Refused);
    }

    [Fact]
    public async Task A_picked_link_of_the_server_brings_what_it_leads_to_under_its_own_name()
    {
        TestServer.Shell($"mkdir -p {R("s")}/real/sub {R("s")}/in && cd {R("s")} && printf one > real/one && printf two > real/sub/two && ln -s /etc/passwd real/inner && ln -s ../real/one in/file && ln -s file in/chain && ln -s ../real in/folder");
        var at = R("s") + "/in";
        Directory.CreateDirectory(L("s"));
        await using var q = Queue();
        q.Enqueue([await Follow(Down(at + "/chain", L(@"s\chain"))), await Follow(Down(at + "/folder", L(@"s\folder")))]);
        await Settle(q);
        Assert.Equal("one one two", $"{File.ReadAllText(L(@"s\chain"))} {File.ReadAllText(L(@"s\folder\one"))} {File.ReadAllText(L(@"s\folder\sub\two"))}");
        // A link inside is nobody's choice.
        Assert.Equal("link, not followed", Assert.Single(q.Snapshot(), j => j.State == TransferState.Skipped).Reason);
        Assert.False(Path.Exists(L(@"s\folder\inner")));
        Assert.Equal("one", TestServer.Shell($"cat {R("s")}/real/one"));
    }

    [Fact]
    public async Task A_picked_junction_of_this_PC_sends_the_folder_it_leads_to()
    {
        Directory.CreateDirectory(L(@"p\real\sub")); Directory.CreateDirectory(L(@"p\other"));
        File.WriteAllText(L(@"p\real\sub\two"), "two"); File.WriteAllText(L(@"p\other\secret"), "secret");
        Junction.Create(L(@"p\link"), L(@"p\real")); Junction.Create(L(@"p\real\inner"), L(@"p\other"));
        TestServer.Shell($"mkdir {R("p")}");
        await using var q = Queue();
        q.Enqueue([await Follow(Up(L(@"p\link"), R("p") + "/link"))]);
        await Settle(q);
        Assert.Equal("link link/sub link/sub/two", TestServer.Shell($"cd {R("p")} && find . -mindepth 1 | sed 's|^./||' | sort | xargs"));
        Assert.Equal("link, not followed", Assert.Single(q.Snapshot(), j => j.State == TransferState.Skipped).Reason);
    }

    [Fact]
    public async Task What_is_no_link_comes_back_as_it_is()
    {
        Remote("plain", "x");
        var request = Down(R("plain"), L("plain")) with { Move = true };
        Assert.Equal(new PickedTransfer(request, "/somewhere"), await Follow(request, "/somewhere"));
    }

    [Fact]
    public async Task A_link_that_cannot_be_used_is_refused_with_the_reason()
    {
        var d = R("no");
        TestServer.Shell($"mkdir -p {d}/in/deep {d}-other && cd {d}/in && ln -s /nowhere/at/all gone && ln -s missing gone2 && ln -s loop loop && ln -s .. up && ln -s . self && ln -s / root && mkfifo pipe && ln -s pipe topipe && printf x > f && ln -s f ok && ln -s f 'a\\b' && ln -s ../../{_id}-no-other beside");
        foreach (var n in new[] { "gone", "gone2", "loop" }) Assert.Contains("leads nowhere", await RefusedAsync(Down($"{d}/in/{n}", L(n))));
        foreach (var n in new[] { "up", "self", "root" }) Assert.Contains("contains the link itself", await RefusedAsync(Down($"{d}/in/{n}", L(n))));
        Assert.Contains("not a regular file", await RefusedAsync(Down(d + "/in/topipe", L("topipe"))));
        // The name of the link counts here, not that of the target: it would land in another folder.
        Assert.Contains("\"\\\"", await RefusedAsync(Down(d + "/in/a\\b", L("a") + "\\b")));
        Assert.Contains("replaced meanwhile", await RefusedAsync(Down(d + "/in/ok", L("ok")), d));
        Assert.Contains("not moved", await RefusedAsync(Down(d + "/in/ok", L("ok")) with { Move = true }));
        // A name that only begins like the folder around the link is another folder.
        Assert.Null((await Follow(Down(d + "/in/beside", L("beside")))).Refused);

        Directory.CreateDirectory(L(@"no\in")); Directory.CreateDirectory(L("gone"));
        Junction.Create(L(@"no\in\up"), L("no")); Junction.Create(L(@"no\in\gone"), L("gone")); Junction.Create(L(@"no\in\ok"), L("gone"));
        Assert.Contains("contains the link itself", await RefusedAsync(Up(L(@"no\in\up"), R("x"))));
        Assert.Contains("not moved", await RefusedAsync(Up(L(@"no\in\ok"), R("x")) with { Move = true }));
        Directory.Delete(L("gone"));
        Assert.Contains("leads nowhere", await RefusedAsync(Up(L(@"no\in\gone"), R("x"))));
    }

    [Fact]
    public async Task What_is_refused_shows_in_the_list_and_the_rest_goes_on()
    {
        TestServer.Shell($"ln -s /nowhere {R("bad")}"); Remote("good", "good");
        await using var q = Queue();
        var ids = q.Enqueue([await Follow(Down(R("bad"), L("bad"))), await Follow(Down(R("good"), L("good")))]);
        await Settle(q);
        Assert.Equal([TransferState.Skipped, TransferState.Done], ids.Select(i => q.Find(i)!.State));
        Assert.Contains("leads nowhere", q.Find(ids[0])!.Reason);
        Assert.False(Path.Exists(L("bad")));
    }

    [Fact]
    public async Task A_folder_that_took_the_place_of_the_target_is_not_read()
    {
        // The transfer waits in the list while somebody puts a link where the target was.
        TestServer.Shell($"mkdir -p {R("t")}/real {R("t")}/private && cd {R("t")} && printf own > real/f && printf private > private/f && ln -s real/f file && ln -s real folder");
        var file = await Follow(Down(R("t") + "/file", L("t-file")));
        TestServer.Shell($"cd {R("t")} && mv real was && ln -s private real");
        await using var q = Queue();
        q.Enqueue([file]);
        await Settle(q);
        Assert.Equal(TransferState.Failed, q.Snapshot().Single().State);
        Assert.False(File.Exists(L("t-file")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_on_the_way_to_the_target_that_was_swapped_is_not_read(bool duringTheList)
    {
        // "sub" stays a folder all the time. What is swapped for a link is the folder around it.
        TestServer.Shell($"mkdir -p {R("t")}/real/sub {R("t")}/private/sub && cd {R("t")} && printf own > real/sub/f && printf private > private/sub/secret && ln -s real/sub folder");
        void Swap() => TestServer.Shell($"cd {R("t")} && mv real was && ln -s private real");
        var folder = await Follow(Down(R("t") + "/folder", L("t-folder"), true));
        int listed = 0;
        await using var q = new TransferQueue(_ => server.ConnectAsync(), retryDelay: TimeSpan.FromMilliseconds(100), remover: new PermanentRemover()) { Listed = _ => { if (listed++ == 0 && duringTheList) Swap(); } };
        if (!duringTheList) Swap();
        q.Enqueue([folder]);
        await Settle(q);
        Assert.Equal(duringTheList ? 1 : 0, listed);
        var job = Assert.Single(q.Snapshot());   // Not one name of the other folder.
        Assert.Equal(TransferState.Failed, job.State);
        Assert.Contains("was replaced", job.Reason);
        Assert.Empty(Directory.Exists(L("t-folder")) ? Directory.GetFileSystemEntries(L("t-folder")) : []);
    }

    [Fact]
    public async Task A_folder_below_the_target_that_was_swapped_is_not_read()
    {
        TestServer.Shell($"mkdir -p {R("t")}/real/a/b {R("t")}/private/b && cd {R("t")} && printf own > real/a/b/f && printf private > private/b/secret && ln -s real folder");
        await using var q = Queue(workers: 1);
        bool swapped = false;
        // "a" was read and checked, and "b" from its list waits.
        q.Changed += (_, j) => { if (!swapped && j.Request.RemotePath.EndsWith("/a/b", StringComparison.Ordinal)) { swapped = true; TestServer.Shell($"cd {R("t")} && mv real/a was && ln -s ../private real/a"); } };
        q.Enqueue([await Follow(Down(R("t") + "/folder", L("t-folder"), true))]);
        await Settle(q);
        Assert.True(swapped);
        Assert.Contains("was replaced", Assert.Single(q.Snapshot(), j => j.State == TransferState.Failed).Reason);
        // Only here: other tests put links that lead round in a circle beside it.
        Assert.Empty(Directory.Exists(L("t-folder")) ? Directory.GetFiles(L("t-folder"), "secret", SearchOption.AllDirectories) : []);
    }

    [Fact]
    public async Task A_folder_directly_below_the_root_and_one_kept_since_the_last_start_still_arrive()
    {
        TestServer.Shell($"mkdir -p {R("k")}/real/sub && printf one > {R("k")}/real/sub/one && ln -s real {R("k")}/folder && ln -s /media {R("k")}/top");
        var top = await Follow(Down(R("k") + "/top", L("k-top"), true));
        Assert.Equal(("/media", "/", null), (top.Request.RemotePath, top.SourceFolder, top.Refused));
        var picked = await Follow(Down(R("k") + "/folder", L("k-folder"), true));
        var left = new TransferJob(Guid.NewGuid(), picked.Request) { SourceFolder = picked.SourceFolder, State = TransferState.Paused, IsLeftOver = true };
        await using var q = Queue();
        Assert.True(q.Restore([left], []));
        q.Resume(left.Id);
        q.Enqueue([top]);
        await Settle(q);
        Assert.All(q.Snapshot(), j => Assert.Equal(TransferState.Done, j.State));
        Assert.Equal("one", File.ReadAllText(L(@"k-folder\sub\one")));
        Assert.Equal(TestServer.Shell("ls /media | sort | tr '\\n' ' '").Trim(), string.Join(' ', Directory.GetDirectories(L("k-top")).Select(Path.GetFileName).Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData(TransferDirection.Upload, ConflictAction.Overwrite)]
    [InlineData(TransferDirection.Upload, ConflictAction.KeepBoth)]
    [InlineData(TransferDirection.Upload, ConflictAction.Skip)]
    [InlineData(TransferDirection.Upload, ConflictAction.Cancel)]
    [InlineData(TransferDirection.Download, ConflictAction.Overwrite)]
    [InlineData(TransferDirection.Download, ConflictAction.KeepBoth)]
    [InlineData(TransferDirection.Download, ConflictAction.Skip)]
    public async Task A_folder_copied_onto_a_link_asks_and_never_writes_through_it(TransferDirection direction, ConflictAction action)
    {
        bool up = direction == TransferDirection.Upload;
        var n = $"f-{action}";
        if (up)
        {
            Directory.CreateDirectory(L(n + @"\sub")); File.WriteAllText(L(n + @"\sub\new"), "new");
            TestServer.Shell($"mkdir -p {R(n)}-to/goal && cd {R(n)}-to && printf keep > goal/keep && ln -s goal folder");
        }
        else
        {
            TestServer.Shell($"mkdir -p {R(n)}/sub && printf new > {R(n)}/sub/new");
            Directory.CreateDirectory(L(n + @"-to\goal")); File.WriteAllText(L(n + @"-to\goal\keep"), "keep");
            Junction.Create(L(n + @"-to\folder"), L(n + @"-to\goal"));
        }
        string Seen(string dir) => up ? TestServer.Shell($"cd {R(n)}-to && ls {dir} | xargs") : string.Join(' ', Directory.EnumerateFileSystemEntries(L(n + "-to\\" + dir)).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        bool IsLink() => up ? TestServer.Shell($"[ -L {R(n)}-to/folder ] && echo yes || echo no") == "yes" : new DirectoryInfo(L(n + @"-to\folder")).LinkTarget is not null;
        var resolver = new Resolver(action);
        await using var q = Queue(resolver);
        var id = q.Enqueue(up ? Up(L(n), R(n) + "-to/folder", true) : Down(R(n), L(n + @"-to\folder"), true))[0];
        await Settle(q);
        var asked = Assert.Single(resolver.Asked);
        Assert.Equal(("folder", true, true), (asked.Name, asked.DestinationIsLink, asked.SourceIsFolder));
        Assert.Equal("keep", Seen("goal"));
        Assert.Equal(action != ConflictAction.Overwrite, IsLink());
        Assert.Equal(action == ConflictAction.KeepBoth ? "folder folder (2) goal" : "folder goal", Seen("."));
        Assert.Equal(action switch { ConflictAction.Skip => TransferState.Skipped, ConflictAction.Cancel => TransferState.Cancelled, _ => TransferState.Done }, q.Find(id)!.State);
        if (action is ConflictAction.Overwrite or ConflictAction.KeepBoth) Assert.Equal("new", Seen(action == ConflictAction.Overwrite ? "folder/sub" : up ? "'folder (2)/sub'" : "folder (2)/sub"));
    }

    [Fact]
    public async Task A_folder_keeps_the_name_it_got_when_it_goes_on_later()
    {
        Directory.CreateDirectory(L("k")); File.WriteAllText(L(@"k\f"), "x");
        TestServer.Shell($"mkdir {R("kgoal")} && ln -s {R("kgoal")} {R("k")}");
        await using var q = Queue(new Resolver((_, _) => throw new InvalidOperationException("asked again")));
        var job = new TransferJob(Guid.NewGuid(), Up(L("k"), R("k"), true)) { State = TransferState.Paused, DestinationName = $"{_id}-k (2)" };
        Assert.True(q.Restore([job], []));
        q.Resume(job.Id);
        await Settle(q);
        Assert.Equal(TransferState.Done, q.Find(job.Id)!.State);
        Assert.Equal("x", TestServer.Shell($"cat '{R("k (2)")}/f'; ls {R("kgoal")}"));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public async Task Only_the_link_that_was_asked_about_is_removed(bool always, int times)
    {
        // Another link is there when the answer comes.
        Directory.CreateDirectory(L("c")); File.WriteAllText(L(@"c\f"), "x");
        TestServer.Shell($"mkdir {R("c1")} {R("c2")} && ln -s {R("c1")} {R("c")}");
        int asked = 0;
        var resolver = new Resolver((_, _) =>
        {
            if (++asked == 1 || always) TestServer.Shell($"rm {R("c")} && ln -s {R("c2")} {R("c")} && touch -h -d '2020-01-0{asked}' {R("c")}");
            return Task.FromResult(new ConflictDecision(asked == 1 || always ? ConflictAction.Overwrite : ConflictAction.Skip));
        });
        await using var q = Queue(resolver);
        var id = q.Enqueue(Up(L("c"), R("c"), true))[0];
        await Settle(q);
        Assert.Equal(times, asked);
        Assert.Equal(always ? TransferState.Failed : TransferState.Skipped, q.Find(id)!.State);
        Assert.Equal("symbolic link", TestServer.Shell($"stat -c %F {R("c")}"));
        Assert.Equal("", TestServer.Shell($"ls {R("c1")} {R("c2")} | grep f$ || true"));
    }
}
