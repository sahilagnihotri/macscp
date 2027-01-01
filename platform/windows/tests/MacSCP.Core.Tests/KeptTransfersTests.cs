using System.Text.Json.Nodes;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Tests;

/// <summary>Transfers that are not finished come back after the next login to the same server.</summary>
public sealed class KeptTransfersTests(TestServer server) : QueueTestBase(server), IClassFixture<TestServer>
{
    private static readonly TransferOwner Me = new("server.example", 22, "me");
    private string Folder => L("kept");
    private string[] Files(string pattern = "*.json") => Directory.Exists(Folder) ? Directory.GetFiles(Folder, pattern) : [];

    /// <summary>Tells when something starts, and never gets a connection.</summary>
    private TransferQueue Idle() => Queue(connect: _ => { Interlocked.Increment(ref _started); return Task.FromException<SftpSession>(new InvalidOperationException("Something started")); });
    private int _started;

    private sealed class OnlyInside(string folder) : ILocalRemover
    {
        public void RemoveFile(string path) { Assert.StartsWith(folder + "\\", path); File.Delete(path); }
        public void RemoveTree(string path) => Assert.Fail("A move must not delete a tree: " + path);
    }

    private TransferQueue Mover(IConflictResolver? resolver = null, ConflictPolicy policy = ConflictPolicy.Ask) =>
        new(_ => server.ConnectAsync(), resolver, policy, maxConcurrent: 1, retryDelay: TimeSpan.FromMilliseconds(100), remover: new OnlyInside(server.Local));

    private static TransferJob Job(string name, Guid? id = null) => new(id ?? Guid.NewGuid(), Up(@"C:\none\" + name, "/none/" + name)) { State = TransferState.Paused };

    /// <summary>One run of the app that has these jobs and ends.</summary>
    private async Task LeaveAsync(TransferOwner owner, params TransferJob[] jobs)
    {
        await using var q = Idle();
        await using var kept = new KeptTransfers(Folder, owner, q);
        await kept.Taken;
        Assert.True(q.Restore(jobs, []));
    }

    private async Task<(IReadOnlyList<TransferJob> Jobs, IReadOnlyList<string> Damaged)> ComeBackAsync(TransferOwner owner)
    {
        await using var q = Idle();
        await using var kept = new KeptTransfers(Folder, owner, q);
        var damaged = await kept.Taken;
        return (q.Snapshot(), damaged);
    }

    [Fact]
    public async Task A_list_that_cannot_be_written_promises_nothing_until_it_can()
    {
        await using var q = Idle();
        await using var kept = new KeptTransfers(Folder, Me, q);
        await kept.Taken;
        Assert.True(kept.IsWorking);
        var mine = Path.ChangeExtension(Assert.Single(Files("*.lock")), ".tmp");
        using (new FileStream(mine, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            q.Restore([Job("a")], []);
            await WaitAsync(() => !kept.IsWorking);
            Assert.Empty(Files());
        }
        await WaitAsync(() => kept.IsWorking);
        Assert.Single(Files());

        static async Task WaitAsync(Func<bool> done) { for (var end = DateTime.UtcNow.AddSeconds(60); !done(); await Task.Delay(20)) Assert.True(DateTime.UtcNow < end, "Waited in vain"); }
    }

    [Fact]
    public async Task Everything_the_checks_need_comes_back_and_nothing_starts()
    {
        var time = new DateTimeOffset(2026, 5, 4, 3, 2, 1, TimeSpan.Zero).AddTicks(1234567);
        var root = Guid.NewGuid();
        var full = new TransferJob(Guid.NewGuid(), new(TransferDirection.Download, @"C:\to\a", "/from/a", false, true, new(12, time), @"\\?\C:\to"))
        {
            Root = root, Batch = Guid.NewGuid(), SourceFolder = "/real/from", DestinationName = "a (2)", Replaced = new("a", FileKind.Symlink, 7, time, 0x180, (1000, 100)),
            State = TransferState.Paused, TotalBytes = 500, BytesDone = 200,
        };
        var failed = new TransferJob(Guid.NewGuid(), Up(@"\\pc\share\d", "/d", true)) { State = TransferState.Failed, Reason = "No right \"to\" it\nat all" };
        var folder = new TransferJob(root, new(TransferDirection.Download, @"C:\to", "/from", true, true)) { SourceFolder = "/real", Batch = full.Batch };
        await using (var q = Idle())
        await using (var kept = new KeptTransfers(Folder, Me, q)) q.Restore([full, failed, Job("done") with { State = TransferState.Paused }], [folder, folder with { Root = Guid.NewGuid() }]);

        await using var next = Idle();
        await using var again = new KeptTransfers(Folder, Me with { Host = "SERVER.example" }, next);
        Assert.Empty(await again.Taken);
        Assert.Equal([full with { IsLeftOver = true }, failed with { IsLeftOver = true }], next.Snapshot().Take(2));
        // Only the one that still has something to wait for.
        Assert.Equal([folder with { IsLeftOver = true, State = TransferState.Paused }], next.Unfinished().MovedFolders);
        await Task.Delay(300);
        Assert.Equal(0, _started);
        Assert.True(next.IsIdle);
        next.Resume(full.Id);
        Assert.False(next.Find(full.Id)!.IsLeftOver);
    }

    [Fact]
    public async Task What_is_finished_or_cancelled_is_not_kept()
    {
        File.WriteAllText(L("ok"), "1");
        await using (var q = Queue())
        await using (var kept = new KeptTransfers(Folder, Me, q))
        {
            var ids = q.Enqueue(Up(L("ok"), R("ok")), Up(L("missing"), R("missing")), Up(L("gone"), R("gone")));
            await Settle(q);
            q.Cancel(ids[2]);
            await Until(() => Files().Length == 1);   // Not only at the end: the app may be ended by force.
        }
        Assert.Equal(L("missing"), Assert.Single((await ComeBackAsync(Me)).Jobs).Request.LocalPath);
        await using (var q = Idle())
        await using (var kept = new KeptTransfers(Folder, Me, q))
        {
            await kept.Taken;
            foreach (var j in q.Snapshot()) Assert.True(q.Remove(j.Id));
        }
        Assert.Empty(Directory.GetFiles(Folder));   // Neither a list nor a lock stays behind.
    }

    [Fact]
    public async Task Only_a_login_to_the_same_server_as_the_same_user_gets_them()
    {
        await LeaveAsync(Me, Job("a"));
        foreach (var other in new[] { Me with { Host = "other.example" }, Me with { Port = 2222 }, Me with { Username = "Me" } }) Assert.Empty((await ComeBackAsync(other)).Jobs);
        Assert.Single((await ComeBackAsync(Me)).Jobs);
        Assert.Single((await ComeBackAsync(Me)).Jobs);   // Looked at and left again.
    }

    [Fact]
    public async Task A_running_copy_of_the_app_keeps_its_own()
    {
        await using (var first = Idle())
        await using (var kept = new KeptTransfers(Folder, Me, first))
        {
            first.Restore([Job("a")], []);
            await Until(() => Files().Length == 1);
            Assert.Empty((await ComeBackAsync(Me)).Jobs);
            Assert.Single(Files());
        }
        Assert.Single((await ComeBackAsync(Me)).Jobs);
    }

    [Fact]
    public async Task An_end_in_the_middle_of_taking_over_brings_nothing_twice()
    {
        var job = Job("a");
        await LeaveAsync(Me, job, Job("b"));
        File.Copy(Files().Single(), Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".json"));
        Assert.Equal(2, (await ComeBackAsync(Me)).Jobs.Count);
        Assert.Single(Files());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ \"version\": 1, \"ho")]
    [InlineData("no guard")]
    [InlineData("relative")]
    [InlineData("steered")]
    public async Task A_damaged_list_is_moved_aside_and_told(string text)
    {
        await LeaveAsync(Me with { Port = 1 }, Job("other"));
        await LeaveAsync(Me, Job("a") with { DestinationName = "b" });
        var file = Files().Single(f => File.ReadAllText(f).Contains("\"port\":22"));
        var good = JsonNode.Parse(File.ReadAllText(file))!;
        var first = good["jobs"]![0]!.AsObject();
        if (text == "no guard") Assert.True(first.Remove("sourceFolder"));   // Would read as "not known", and the check would not be made.
        if (text == "relative") first["local"] = "a";
        if (text == "steered") first["destinationName"] = "../b";
        File.WriteAllText(file, text is "no guard" or "relative" or "steered" ? good.ToJsonString() : text);
        var (jobs, damaged) = await ComeBackAsync(Me);
        Assert.Empty(jobs);
        Assert.Equal([Path.ChangeExtension(file, ".damaged")], damaged);
        Assert.True(File.Exists(damaged[0]));
        Assert.Empty((await ComeBackAsync(Me)).Damaged);
        Assert.Single((await ComeBackAsync(Me with { Port = 1 })).Jobs);
    }

    [Fact]
    public async Task A_list_of_a_newer_version_is_left_alone()
    {
        await LeaveAsync(Me, Job("a"));
        var file = Files().Single();
        var text = File.ReadAllText(file).Replace("\"version\":2", "\"version\":3,\"new\":true");
        File.WriteAllText(file, text);
        var (jobs, damaged) = await ComeBackAsync(Me);
        Assert.Empty(jobs); Assert.Empty(damaged);
        Assert.Equal(text, File.ReadAllText(file));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private async Task<(string[] Names, int Expired, int LeftOut)> ComeBackAsync(Clock clock, int limit = KeptTransfers.Limit, Action<TransferQueue>? then = null)
    {
        await using var q = Idle();
        await using var kept = new KeptTransfers(Folder, Me, q, null, clock, limit);
        Assert.Empty(await kept.Taken);
        var names = q.Snapshot().Select(j => j.Name).ToArray();
        then?.Invoke(q);
        return (names, kept.Expired, kept.LeftOut);
    }

    [Fact]
    public async Task What_nobody_has_gone_on_with_for_30_days_does_not_come_back()
    {
        var clock = new Clock();
        TransferJob old = Job("old"), used = Job("used");
        var folder = new TransferJob(old.Root, new(TransferDirection.Upload, @"C:\none", "/none", true, true)) { SourceFolder = @"C:\none" };
        await ComeBackAsync(clock, then: q => q.Restore([old with { IsLeftOver = false }, used with { IsLeftOver = false }], [folder]));
        clock.Now += TimeSpan.FromDays(20);
        // Being looked at does not make it younger. Going on with it does.
        Assert.Equal((2, 0), Counts(await ComeBackAsync(clock, then: q => q.Resume(used.Id))));
        clock.Now += TimeSpan.FromDays(10);
        Assert.Equal((2, 0), Counts(await ComeBackAsync(clock)));   // Exactly 30 days.
        clock.Now += TimeSpan.FromMinutes(1);
        var (names, expired, _) = await ComeBackAsync(clock, then: q => Assert.Empty(q.Unfinished().MovedFolders));
        Assert.Equal(["used"], names);
        Assert.Equal(1, expired);
        Assert.Equal((1, 0), Counts(await ComeBackAsync(clock)));   // Told once.
        clock.Now += TimeSpan.FromDays(40);
        Assert.Equal((0, 1), Counts(await ComeBackAsync(clock)));
        Assert.Empty(Directory.GetFiles(Folder));

        static (int, int) Counts((string[] Names, int Expired, int) r) => (r.Names.Length, r.Expired);
    }

    [Fact]
    public async Task A_program_that_runs_for_weeks_writes_the_day_it_ended()
    {
        var clock = new Clock();
        await ComeBackAsync(clock, then: q =>
        {
            q.Restore([Job("a") with { IsLeftOver = false }], []);
            SpinWait.SpinUntil(() => Files().Length == 1, TimeSpan.FromSeconds(60));
            clock.Now += TimeSpan.FromDays(31);
        });
        Assert.Equal(["a"], (await ComeBackAsync(clock)).Names);
    }

    [Theory, InlineData(1, 1), InlineData(29, 1), InlineData(31, 0)]
    public async Task A_list_without_dates_is_as_old_as_its_file(int days, int comeBack)
    {
        await LeaveAsync(Me, Job("a"));
        var file = Files().Single();
        var list = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        list["version"] = 1;
        Assert.True(list.Remove("leftOut") && list["jobs"]![0]!.AsObject().Remove("since"));
        File.WriteAllText(file, list.ToJsonString());
        var clock = new Clock();
        File.SetLastWriteTimeUtc(file, clock.Now.AddDays(-days).UtcDateTime);
        var (names, expired, _) = await ComeBackAsync(clock);
        Assert.Equal((comeBack, 1 - comeBack), (names.Length, expired));
    }

    [Fact]
    public async Task A_list_holds_so_many_and_says_how_many_it_left_out()
    {
        var clock = new Clock();
        await using (var q = Idle())
        await using (var kept = new KeptTransfers(Folder, Me, q, r => !r.LocalPath.EndsWith("x"), clock, limit: 3))
        {
            await kept.Taken;
            q.Restore([Job("x"), Job("a"), Job("b"), Job("c")], []);
            Assert.Equal(0, kept.TooMany);
            q.Restore([Job("d"), Job("e")], []);
            Assert.Equal(2, kept.TooMany);
        }
        var (names, expired, leftOut) = await ComeBackAsync(clock, limit: 3);
        Assert.Equal(["a", "b", "c"], names);
        Assert.Equal((0, 2), (expired, leftOut));
        Assert.Equal(0, (await ComeBackAsync(clock, limit: 3)).LeftOut);   // Told once.
        Assert.Equal(50_000, KeptTransfers.Limit);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_last_save_that_fails_is_known(bool something)
    {
        await using var q = Idle();
        var kept = new KeptTransfers(Folder, Me, q);
        await kept.Taken;
        Directory.CreateDirectory(Path.ChangeExtension(Assert.Single(Files("*.lock")), ".tmp"));
        if (something) q.Restore([Job("a")], []);
        await kept.DisposeAsync();
        Assert.Equal(something, kept.IsLost);
        Assert.Empty(Files());
    }

    [Fact]
    public async Task A_folder_that_cannot_be_written_is_said_and_stops_nothing()
    {
        File.WriteAllText(Folder, "a file is in the way");
        File.WriteAllText(L("w"), "1");
        await using var q = Queue();
        await using var kept = new KeptTransfers(Folder, Me, q);
        Assert.False(kept.IsWorking);
        var id = q.Enqueue(Up(L("w"), R("w")))[0];
        await Settle(q);
        Assert.Equal(TransferState.Done, q.Find(id)!.State);
    }

    [Fact]
    public async Task Progress_is_no_reason_to_write()
    {
        File.WriteAllBytes(L("big"), TestServer.Bytes(30_000_000));
        await using var q = Queue();
        var during = new List<long>();
        q.Changed += (_, j) => { if (j is { State: TransferState.Running, BytesDone: > 0 }) during.Add(q.Revision); };
        q.Enqueue(Up(L("big"), R("big")));
        await Settle(q);
        Assert.NotEmpty(during);
        Assert.Single(during.Distinct());
        Assert.True(q.Revision > during[0]);   // Its end is one.
    }

    /// <summary>A move of a folder with two files that ends after the first one. The second one waits for an answer then.</summary>
    private async Task LeaveMoveAsync(bool up)
    {
        var date = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Directory.CreateDirectory(L("mv")); Directory.CreateDirectory(L("victim"));
        foreach (var folder in new[] { "mv", "victim" }) foreach (var name in new[] { "a", "b" })
        {
            var file = Path.Combine(L(folder), name);
            File.WriteAllText(file, "the new " + name); File.SetLastWriteTimeUtc(file, date);
        }
        TestServer.Shell($"mkdir {R("mv")} {R("victim")}; for d in {R("mv")} {R("victim")}; do cd $d; printf 'the new a' > a; printf 'the new b' > b; touch -d '2020-01-01 00:00:00' a b; done");
        if (up) TestServer.Shell($"rm {R("mv")}/a"); else File.Delete(Path.Combine(L("mv"), "a"));
        var asked = new TaskCompletionSource();
        var resolver = new Resolver(async (_, ct) => { asked.TrySetResult(); await Task.Delay(-1, ct); throw new InvalidOperationException(); });
        await using var q = Mover(resolver);
        await using (var kept = new KeptTransfers(Folder, Me, q))
        {
            var here = up ? NativeFile.RealFolder(server.Local) : (await server.Session.RealPathAsync(server.Remote));
            var there = up ? await server.Session.RealPathAsync(server.Remote) : NativeFile.RealFolder(server.Local);
            q.Enqueue([new TransferRequest(up ? TransferDirection.Upload : TransferDirection.Download, L("mv"), R("mv"), true, Move: true, TargetFolder: there)], here);
            await asked.Task.WaitAsync(TimeSpan.FromMinutes(5));
            await q.DisposeAsync();
        }
        Assert.False(up ? File.Exists(Path.Combine(L("mv"), "a")) : TestServer.Shell($"ls {R("mv")}").Contains('a'));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_move_goes_on_and_removes_the_originals_and_the_empty_folder(bool up)
    {
        await LeaveMoveAsync(up);
        await using var q = Mover(policy: ConflictPolicy.Overwrite);
        await using var kept = new KeptTransfers(Folder, Me, q);
        await kept.Taken;
        var job = Assert.Single(q.Snapshot());
        Assert.Equal(("b", TransferState.Paused, true), (job.Name, job.State, job.Request.Move));
        q.Resume(job.Id);
        await Settle(q);
        Assert.Equal((TransferState.Done, null), (q.Find(job.Id)!.State, q.Find(job.Id)!.Reason));
        if (up) Assert.False(Directory.Exists(L("mv"))); else Assert.Equal("", TestServer.Shell($"ls -d {R("mv")} 2>/dev/null || true"));
        Assert.Equal("the new b", up ? TestServer.Shell($"cat {R("mv")}/b") : File.ReadAllText(Path.Combine(L("mv"), "b")));
    }

    /// <summary>Between two runs there is a lot of time to put a link in the place of a folder.</summary>
    [Theory, InlineData(true, true), InlineData(true, false), InlineData(false, true), InlineData(false, false)]
    public async Task A_folder_that_was_swapped_between_the_runs_is_noticed(bool up, bool source)
    {
        await LeaveMoveAsync(up);
        if (up == source) { Directory.Move(L("mv"), L("was")); Junction.Create(L("mv"), L("victim")); }
        else TestServer.Shell($"mv {R("mv")} {R("was")} && ln -s {R("victim")} {R("mv")}");
        if (up == source) File.WriteAllText(Path.Combine(L("victim"), "b"), source ? "the new b" : "victim"); else TestServer.Shell($"printf '{(source ? "the new b" : "victim")}' > {R("victim")}/b");
        await using var q = Mover(policy: ConflictPolicy.Overwrite);
        await using var kept = new KeptTransfers(Folder, Me, q);
        await kept.Taken;
        var job = Assert.Single(q.Snapshot());
        q.Resume(job.Id);
        await Settle(q);
        Assert.Equal(TransferState.Failed, q.Find(job.Id)!.State);
        Assert.Contains("was replaced", q.Find(job.Id)!.Reason);
        Assert.Equal(source ? "the new b" : "victim", up == source ? File.ReadAllText(Path.Combine(L("victim"), "b")) : TestServer.Shell($"cat {R("victim")}/b"));
    }
}
