using System.Collections.Concurrent;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Tests;

/// <summary>What the tests of the queue share. There are two classes, because the tests of one class wait for each other.</summary>
public abstract class QueueTestBase(TestServer server)
{
    protected readonly TestServer server = server;
    protected const string Part = SftpSession.PartSuffix;
    protected readonly string _id = Guid.NewGuid().ToString("N")[..8];
    protected string R(string n) => $"{server.Remote}/{_id}-{n}";
    protected string L(string n) => Path.Combine(server.Local, $"{_id}-{n}");
    protected static TransferRequest Up(string l, string r, bool dir = false) => new(TransferDirection.Upload, l, r, dir);
    protected static TransferRequest Down(string r, string l, bool dir = false) => new(TransferDirection.Download, l, r, dir);

    protected sealed class Resolver(Func<ConflictInfo, CancellationToken, Task<ConflictDecision>> answer) : IConflictResolver
    {
        public ConcurrentQueue<ConflictInfo> Asked { get; } = new();
        public int AtOnce, MaxAtOnce;
        public Resolver(ConflictAction action, bool all = false) : this((_, _) => Task.FromResult(new ConflictDecision(action, all))) { }
        public async Task<ConflictDecision> ResolveAsync(ConflictInfo info, CancellationToken ct)
        {
            Asked.Enqueue(info);
            MaxAtOnce = Math.Max(MaxAtOnce, Interlocked.Increment(ref AtOnce));
            try { return await answer(info, ct); } finally { Interlocked.Decrement(ref AtOnce); }
        }
    }

    protected TransferQueue Queue(IConflictResolver? resolver = null, SessionFactory? connect = null, ConflictPolicy policy = ConflictPolicy.Ask, int workers = 2) =>
        new(connect ?? (_ => server.ConnectAsync()), resolver, policy, workers, retryDelay: TimeSpan.FromMilliseconds(100));

    protected static async Task Settle(TransferQueue q)
    {
        // Fails when nothing moves any more, not after a fixed time: on a busy PC a transfer can need minutes.
        var idle = q.WaitUntilIdleAsync();
        string last = "";
        for (var end = DateTime.UtcNow.AddMinutes(8); !idle.IsCompleted;)
        {
            string state = string.Join(", ", q.Snapshot().GroupBy(j => j.State).Select(g => $"{g.Key}: {g.Count()}")) + $", {q.Snapshot().Sum(j => j.BytesDone):N0} bytes";
            Assert.True(state != last && DateTime.UtcNow < end, "The queue does not end. " + state);
            last = state;
            await Task.WhenAny(idle, Task.Delay(TimeSpan.FromSeconds(45)));
        }
        await idle;
        Assert.Equal(0, q.RefusedTransitions);
    }

    protected static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 5000 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), "condition not reached");
    }

    protected void Remote(string name, string text) => TestServer.Shell($"printf '{text}' > '{R(name)}'");

    protected static SessionFactory Through(TestServer server, CuttableProxy proxy) => async ct =>
    {
        var s = new SftpSession(server.Settings() with { Port = proxy.Port, OperationTimeout = TimeSpan.FromSeconds(5) });
        await s.ConnectAsync(ct);
        return s;
    };
}

public sealed class QueueTests(TestServer server) : QueueTestBase(server), IClassFixture<TestServer>
{
    [Fact]
    public async Task Moves_files_both_ways_on_one_session_per_worker()
    {
        int sessions = 0;
        await using var q = Queue(connect: _ => { Interlocked.Increment(ref sessions); return server.ConnectAsync(); });
        var changes = new ConcurrentQueue<(TransferChange, TransferJob)>();
        q.Changed += (c, j) => changes.Enqueue((c, j));
        for (int i = 0; i < 6; i++) File.WriteAllBytes(L($"u{i}"), TestServer.Bytes(300_000, i));
        var ids = q.Enqueue(Enumerable.Range(0, 6).Select(i => Up(L($"u{i}"), R($"u{i}"))));
        await Settle(q);
        Assert.InRange(sessions, 1, 2);
        q.Enqueue(Enumerable.Range(0, 6).Select(i => Down(R($"u{i}"), L($"d{i}"))));
        await Settle(q);
        for (int i = 0; i < 6; i++) Assert.Equal(File.ReadAllBytes(L($"u{i}")), File.ReadAllBytes(L($"d{i}")));
        Assert.All(q.Snapshot(), j => { Assert.Equal(TransferState.Done, j.State); Assert.Equal(300_000, j.BytesDone); Assert.Equal(1, j.Fraction); Assert.Equal(1, j.Attempts); });
        var mine = changes.Where(c => c.Item2.Id == ids[0]).ToList();
        Assert.Equal(TransferChange.Added, mine[0].Item1);
        Assert.Contains(mine, c => c.Item2.State == TransferState.Running);
        Assert.Equal(TransferState.Done, mine[^1].Item2.State);
        q.ClearFinished();
        Assert.Empty(q.Snapshot());
    }

    // Uploads of files that are not there: they end at once and need no server.
    private TransferQueue Offline(int workers, Task? gate = null) => Queue(connect: async _ => { if (gate is not null) await gate; return new SftpSession(server.Settings()); }, workers: workers);

    [Fact]
    public async Task The_work_for_one_job_does_not_grow_with_the_list()
    {
        await using var q = Offline(2);
        q.Enqueue(Enumerable.Range(0, 1000).Select(i => Up(L("none" + i), R("none" + i))));
        await Settle(q);
        Assert.All(q.Snapshot(), j => Assert.Equal((TransferState.Failed, 1), (j.State, j.Attempts)));
        Assert.InRange(q.Looked, 1000, 2000);
    }

    [Fact]
    public async Task Jobs_run_in_the_order_of_the_list_and_one_that_is_put_back_has_its_old_turn()
    {
        var gate = new TaskCompletionSource();
        await using var q = Offline(1, gate.Task);
        var ran = new ConcurrentQueue<string>();
        var was = new Dictionary<Guid, TransferState>();
        q.Changed += (_, j) => { if (j.State == TransferState.Running && was[j.Id] != j.State) ran.Enqueue(j.Name[^1..]); was[j.Id] = j.State; };
        var ids = q.Enqueue("abcdef".Select(c => Up(L("n" + c), R("n" + c))));
        await Until(() => ran.Count == 1);   // The first one waits for its connection.
        q.Pause(ids[1]); q.Cancel(ids[2]); q.Pause(ids[3]);
        q.Enqueue(Up(L("ng"), R("ng")));
        q.Cancel(ids[3]);
        Assert.False(q.Remove(ids[4]));
        Assert.True(q.Remove(ids[3]));
        Assert.Null(q.Find(ids[3]));
        q.Resume(ids[1]); q.Retry(ids[2]);
        Assert.False(q.IsIdle);
        gate.SetResult();
        await Settle(q);
        Assert.True(q.IsIdle);
        Assert.Equal("abcefg", string.Concat(ran));
        Assert.Equal("abcefg", string.Concat(q.Snapshot().Select(j => j.Name[^1])));
        q.Retry(ids[5]); q.Retry(ids[0]);
        await Settle(q);
        Assert.Equal(8, ran.Count);
    }

    [Fact]
    public async Task Folders_expand_links_and_impossible_names_are_listed_as_skipped()
    {
        var d = R("tree");
        TestServer.Shell($"mkdir -p {d}/sub/empty && cd {d} && printf one > one && printf two > sub/two && ln -s /etc/passwd link && touch 'a:b' 'back\\slash' && mkfifo pipe");
        await using var q = Queue();
        q.Enqueue(Down(d, L("tree"), true));
        await Settle(q);
        Assert.Equal("one", File.ReadAllText(L(@"tree\one")));
        Assert.Equal("two", File.ReadAllText(L(@"tree\sub\two")));
        Assert.True(Directory.Exists(L(@"tree\sub\empty")));
        Assert.Equal(["one", "sub"], new DirectoryInfo(L("tree")).EnumerateFileSystemInfos().Select(f => f.Name).Order());
        var skipped = q.Snapshot().Where(j => j.State == TransferState.Skipped).ToDictionary(j => j.Name, j => j.Reason);
        Assert.Equal(["a:b", "back\\slash", "link", "pipe"], skipped.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("link", skipped["link"]);

        Junction.Create(L(@"tree\junction"), server.Local);
        q.Enqueue(Up(L("tree"), R("copy"), true));
        await Settle(q);
        Assert.Equal("one sub", TestServer.Shell($"ls {R("copy")} | xargs"));
        Assert.Equal("two", TestServer.Shell($"cat {R("copy")}/sub/two"));
    }

    [Fact]
    public async Task A_backslash_name_asked_for_directly_does_not_land_in_another_folder()
    {
        TestServer.Shell($"touch '{R("x")}\\y'");
        Directory.CreateDirectory(L("x"));
        await using var q = Queue();
        var id = q.Enqueue(Down(R("x") + "\\y", L("x") + "\\y"))[0];
        await Settle(q);
        Assert.Equal(TransferState.Failed, q.Find(id)!.State);
        Assert.Empty(Directory.GetFiles(L("x")));
    }

    [Fact]
    public async Task Without_anyone_to_ask_nothing_is_overwritten()
    {
        Remote("c", "new"); File.WriteAllText(L("c"), "old");
        await using var q = Queue();
        var id = q.Enqueue(Down(R("c"), L("c")))[0];
        await Settle(q);
        Assert.Equal(TransferState.Skipped, q.Find(id)!.State);
        Assert.Equal("old", File.ReadAllText(L("c")));
    }

    [Theory]
    [InlineData(ConflictAction.Overwrite, TransferState.Done, "new", false)]
    [InlineData(ConflictAction.Skip, TransferState.Skipped, "old", false)]
    [InlineData(ConflictAction.Cancel, TransferState.Cancelled, "old", false)]
    [InlineData(ConflictAction.KeepBoth, TransferState.Done, "old", true)]
    public async Task Answers(ConflictAction action, TransferState state, string content, bool both)
    {
        var n = action + ".txt";
        Remote(n, "new"); File.WriteAllText(L(n), "old");
        var resolver = new Resolver(action);
        await using var q = Queue(resolver);
        var id = q.Enqueue(Down(R(n), L(n)))[0];
        await Settle(q);
        Assert.Equal(state, q.Find(id)!.State);
        Assert.Equal(content, File.ReadAllText(L(n)));
        Assert.Equal(both, File.Exists(L(action + " (2).txt")));
        var asked = Assert.Single(resolver.Asked);
        Assert.Equal((3L, 3L, TransferDirection.Download), (asked.SourceSize, asked.DestinationSize, asked.Direction));
    }

    [Fact]
    public async Task The_question_knows_a_link_and_only_the_link_is_replaced()
    {
        File.WriteAllText(L("l"), "new"); Remote("plain", "old"); Remote("goal", "old"); Remote("d", "new");
        TestServer.Shell($"ln -s {R("goal")} {R("link")}");
        Directory.CreateDirectory(L("inside")); File.WriteAllText(L(@"inside\keep"), "keep");
        Junction.Create(L("junction"), L("inside"));   // Needs no special rights, unlike a link to a file.
        var resolver = new Resolver((i, _) => Task.FromResult(new ConflictDecision(i.Direction == TransferDirection.Upload ? ConflictAction.Overwrite : ConflictAction.Skip)));
        await using var q = Queue(resolver, workers: 1);
        q.Enqueue(Up(L("l"), R("link")), Up(L("l"), R("plain")), Down(R("d"), L("junction")), Down(R("d"), L("l")));
        await Settle(q);
        Assert.Equal([true, false, true, false], resolver.Asked.Select(i => i.DestinationIsLink));
        Assert.Equal("new old regular file", TestServer.Shell($"echo $(cat {R("link")}) $(cat {R("goal")}) $(stat -c %F {R("link")})"));
        Assert.Equal("keep", File.ReadAllText(L(@"junction\keep")));
    }

    [Fact]
    public async Task Questions_come_one_at_a_time_and_apply_to_all_ends_them()
    {
        for (int i = 0; i < 4; i++) { Remote("q" + i, "new"); File.WriteAllText(L("q" + i), "old"); }
        var resolver = new Resolver(async (_, _) => { await Task.Delay(200); return new(ConflictAction.Overwrite, true); });
        await using var q = Queue(resolver);
        q.Enqueue(Enumerable.Range(0, 4).Select(i => Down(R("q" + i), L("q" + i))));
        await Settle(q);
        Assert.Single(resolver.Asked);
        Assert.Equal(1, resolver.MaxAtOnce);
        Assert.All(Enumerable.Range(0, 4), i => Assert.Equal("new", File.ReadAllText(L("q" + i))));
        // It was an answer for those files. The next transfer asks again.
        File.WriteAllText(L("q0"), "precious");
        q.Enqueue(Down(R("q0"), L("q0")));
        await Settle(q);
        Assert.Equal(2, resolver.Asked.Count);

        TestServer.Shell($"mkdir -p {R("all")}/sub && printf new | tee {R("all")}/a > {R("all")}/sub/b");
        Directory.CreateDirectory(L(@"all\sub")); File.WriteAllText(L(@"all\a"), "old"); File.WriteAllText(L(@"all\sub\b"), "old");
        q.Enqueue(Down(R("all"), L("all"), true));
        await Settle(q);
        Assert.Equal(3, resolver.Asked.Count);   // One answer covers a whole tree.
    }

    [Fact]
    public async Task A_folder_in_the_way_fails_instead_of_asking()
    {
        Remote("w", "x"); Directory.CreateDirectory(L("w"));
        await using var q = Queue(policy: ConflictPolicy.Overwrite);
        var id = q.Enqueue(Down(R("w"), L("w")))[0];
        await Settle(q);
        Assert.Equal(TransferState.Failed, q.Find(id)!.State);
        Assert.Contains("already exists", q.Find(id)!.Reason);
    }

    // Slows the server side down enough to act in the middle of a transfer.
    [Fact]
    public async Task Pause_keeps_the_part_resume_continues_cancel_and_retry_work()
    {
        var data = TestServer.Bytes(60_000_000);
        File.WriteAllBytes(L("big"), data);
        await using var q = Queue(workers: 1);
        var paused = new TaskCompletionSource();
        Guid id = default;
        var starts = new ConcurrentQueue<long>();
        q.Changed += (_, j) =>
        {
            if (j.State == TransferState.Running && j.BytesDone > 5_000_000 && !paused.Task.IsCompleted) paused.TrySetResult();
            if (j.State == TransferState.Running && paused.Task.IsCompleted) starts.Enqueue(j.BytesDone);
        };
        id = q.Enqueue(Up(L("big"), R("big")))[0];
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(90));
        q.Pause(id);
        await Settle(q);
        Assert.Equal(TransferState.Paused, q.Find(id)!.State);
        var part = Assert.Single(await server.Session.ListAsync(server.Remote), e => e.Name.StartsWith($"{_id}-big.") && e.Name.EndsWith(Part));
        Assert.InRange(part.Size, 4_000_000, 59_999_999);
        Assert.False(q.Remove(Guid.NewGuid()));

        q.Retry(id);   // only Resume restarts a paused job
        Assert.Equal(TransferState.Paused, q.Find(id)!.State);
        q.Cancel(id);
        Assert.Equal(TransferState.Cancelled, q.Find(id)!.State);
        starts.Clear();
        q.Retry(id);
        await Settle(q);
        Assert.Equal(TransferState.Done, q.Find(id)!.State);
        Assert.True(starts.Min() >= part.Size - SftpSession.Window * SftpSession.ChunkSize, "restarted from zero");
        await server.Session.DownloadAsync(R("big"), L("back"));
        Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(L("back"))));
        Assert.True(q.Remove(id));
    }

    [Theory]
    [InlineData(TransferDirection.Upload, true)]
    [InlineData(TransferDirection.Upload, false)]
    [InlineData(TransferDirection.Download, true)]
    [InlineData(TransferDirection.Download, false)]
    public async Task A_part_of_another_or_changed_file_is_never_continued(TransferDirection direction, bool sameName)
    {
        bool up = direction == TransferDirection.Upload;
        byte[] one = TestServer.Bytes(40_000_000, 1), two = TestServer.Bytes(40_000_000, 2);
        async Task Put(string name, byte[] data)
        {
            File.WriteAllBytes(L(name), data);
            if (!sameName) File.SetLastWriteTimeUtc(L(name), new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));   // Only the path differs.
            if (!up) { await server.Session.UploadAsync(L(name), R(name), overwrite: true); if (sameName) TestServer.Shell($"touch -d '{(data == one ? "2020-01-01" : "2019-01-01")}' {R(name)}"); }
        }
        TransferRequest To(string name) => up ? Up(L(name), R("t")) : Down(R(name), L("t"));
        await Put("a", one);
        await using var q = Queue(workers: 1);
        bool stopped = false;
        q.Changed += (_, j) => { if (!stopped && j.BytesDone > 4_000_000) { stopped = true; ThreadPool.QueueUserWorkItem(_ => q.Cancel(j.Id)); } };
        var first = q.Enqueue(To("a"))[0];
        await Settle(q);
        Assert.Equal(TransferState.Cancelled, q.Find(first)!.State);
        var second = sameName ? "a" : "b";
        await Put(second, two);
        q.Enqueue(To(second));
        await Settle(q);
        if (up) await server.Session.DownloadAsync(R("t"), L("t"));
        Assert.True(two.AsSpan().SequenceEqual(File.ReadAllBytes(L("t"))), "the file is a mix");
    }

    [Fact]
    public async Task A_cut_connection_is_retried_and_the_file_is_right()
    {
        using var proxy = new CuttableProxy();
        var data = TestServer.Bytes(30_000_000);
        File.WriteAllBytes(L("cut"), data);
        await using var q = Queue(connect: Through(server, proxy), workers: 1);
        bool cut = false;
        q.Changed += (_, j) => { if (!cut && j.BytesDone > 3_000_000) { cut = true; ThreadPool.QueueUserWorkItem(_ => proxy.Cut()); } };
        var id = q.Enqueue(Up(L("cut"), R("cut")))[0];
        await Settle(q);
        Assert.Equal((TransferState.Done, 2), (q.Find(id)!.State, q.Find(id)!.Attempts));
        await server.Session.DownloadAsync(R("cut"), L("cut-back"));
        Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(L("cut-back"))));
    }

    [Theory]
    [InlineData(ErrorKind.ConnectionFailed, 3)]
    [InlineData(ErrorKind.AuthenticationFailed, 1)]
    public async Task Retries_end_and_only_for_network_errors(ErrorKind kind, int attempts)
    {
        int calls = 0;
        await using var q = Queue(connect: _ => { Interlocked.Increment(ref calls); throw new MacScpException(kind, "nope"); });
        var id = q.Enqueue(Down("/x", L("x")))[0];
        await Settle(q);
        var j = q.Find(id)!;
        Assert.Equal((TransferState.Failed, "nope", attempts, attempts), (j.State, j.Reason, j.Attempts, calls));
    }

    [Fact]
    public async Task Cancel_while_the_question_is_open()
    {
        Remote("o", "new"); File.WriteAllText(L("o"), "old");
        var resolver = new Resolver(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new(ConflictAction.Overwrite); });
        await using var q = Queue(resolver);
        var id = q.Enqueue(Down(R("o"), L("o")))[0];
        await Until(() => q.Find(id)!.State == TransferState.WaitingForDecision);
        Assert.False(q.Remove(id));
        q.Pause(id); q.Cancel(id);
        await Settle(q);
        Assert.Contains(q.Find(id)!.State, new[] { TransferState.Cancelled, TransferState.Paused });
        Assert.Equal("old", File.ReadAllText(L("o")));
    }

    [Fact]
    public async Task Shutdown_pauses_running_jobs_and_releases_everyone()
    {
        File.WriteAllBytes(L("s"), TestServer.Bytes(60_000_000));
        var q = Queue(workers: 1);
        var ids = q.Enqueue(Up(L("s"), R("s")), Up(L("s"), R("s2")));
        await Until(() => q.Find(ids[0])!.BytesDone > 0);
        var waiting = q.WaitUntilIdleAsync();
        await q.DisposeAsync();
        await waiting.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(TransferState.Paused, q.Find(ids[0])!.State);
        Assert.Equal(TransferState.Queued, q.Find(ids[1])!.State);
        Assert.Empty(q.Enqueue(Up(L("s"), R("s3"))));
    }

    [Theory]
    [InlineData(TransferDirection.Download)]
    [InlineData(TransferDirection.Upload)]
    public async Task Two_jobs_for_one_file_take_turns_and_lose_nothing(TransferDirection direction)
    {
        byte[] one = TestServer.Bytes(6_000_000, 1), two = TestServer.Bytes(6_000_000, 2);
        File.WriteAllBytes(L("one"), one); File.WriteAllBytes(L("two"), two);
        bool up = direction == TransferDirection.Upload;
        await using var q = Queue(policy: ConflictPolicy.KeepBoth);
        if (!up) { q.Enqueue(Up(L("one"), R("one")), Up(L("two"), R("two"))); await Settle(q); }
        int most = 0;
        var ids = q.Enqueue(up ? [Up(L("one"), R("Same.bin")), Up(L("two"), R("Same.bin"))] : [Down(R("one"), L("Same.bin")), Down(R("two"), L("same.BIN"))]);
        while (!q.IsIdle)
        {
            int running = q.Snapshot().Count(j => ids.Contains(j.Id) && j.State == TransferState.Running);
            most = Math.Max(most, running);
            await Task.Delay(2);
        }
        await Settle(q);
        Assert.Equal(1, most);
        Assert.All(ids, id => Assert.Equal(TransferState.Done, q.Find(id)!.State));
        if (up)
        {
            await server.Session.DownloadAsync(R("Same.bin"), L("Same.bin"));
            await server.Session.DownloadAsync(R("Same (2).bin"), L("Same (2).bin"));
        }
        Assert.Equal(one, File.ReadAllBytes(L("Same.bin")));
        Assert.Equal(two, File.ReadAllBytes(L("Same (2).bin")));
    }

    [Fact]
    public async Task Keep_both_does_not_pick_a_name_another_job_is_writing()
    {
        File.WriteAllBytes(L("big"), TestServer.Bytes(40_000_000));
        Remote("small", "small"); File.WriteAllText(L("n.txt"), "old");
        await using (var first = Queue()) { first.Enqueue(Up(L("big"), R("big"))); await Settle(first); }
        TransferQueue q = null!;
        Guid slow = default;
        // The answer comes only once the other job is writing "n (2).txt".
        await using (q = Queue(new Resolver(async (_, _) => { await Until(() => q.Find(slow)!.BytesDone > 0); return new(ConflictAction.KeepBoth); })))
        {
            slow = q.Enqueue(Down(R("big"), L("n (2).txt")))[0];
            var id = q.Enqueue(Down(R("small"), L("n.txt")))[0];
            await Settle(q);
            Assert.EndsWith("n (3).txt", q.Find(id)!.DestinationName);
        }
        Assert.Equal("small", File.ReadAllText(L("n (3).txt")));
        Assert.Equal(40_000_000, new FileInfo(L("n (2).txt")).Length);
        Assert.Equal("old", File.ReadAllText(L("n.txt")));
    }

    /// <summary>Really deletes, but only inside the folder of this test run.</summary>
    private sealed class OnlyInside(string folder) : ILocalRemover
    {
        public void RemoveFile(string path) { Assert.StartsWith(folder + "\\", path); File.Delete(path); }
        public void RemoveTree(string path) => Assert.Fail("A move must not delete a tree: " + path);
    }

    private TransferQueue Mover(IConflictResolver? resolver = null) => new(_ => server.ConnectAsync(), resolver, retryDelay: TimeSpan.FromMilliseconds(100), remover: new OnlyInside(server.Local));

    [Theory]
    [InlineData(TransferDirection.Upload)]
    [InlineData(TransferDirection.Download)]
    public async Task Move_deletes_what_arrived_and_the_empty_folders_and_nothing_else(TransferDirection direction)
    {
        bool up = direction == TransferDirection.Upload;
        void Make(string name)
        {
            if (up) { Directory.CreateDirectory(L(name) + @"\sub\deep"); foreach (var f in new[] { "1", @"sub\2", @"sub\deep\3" }) File.WriteAllText(Path.Combine(L(name), f), f[^1..]); }
            else TestServer.Shell($"mkdir -p {R(name)}/sub/deep && cd {R(name)} && printf 1 > 1 && printf 2 > sub/2 && printf 3 > sub/deep/3");
        }
        string Left(string name) => up ? !Directory.Exists(L(name)) ? "gone" : string.Join(' ', Directory.EnumerateFileSystemEntries(L(name), "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(L(name), p).Replace('\\', '/')).Order(StringComparer.Ordinal))
            : TestServer.Shell($"[ -d {R(name)} ] && cd {R(name)} && find . -mindepth 1 | sed 's|^./||' | LC_ALL=C sort | xargs || echo gone");
        TransferRequest Req(string from, string to) => up ? new(direction, L(from), R(to), true, Move: true) : new(direction, L(to), R(from), true, Move: true);

        Make("m");
        await using var q = Mover();   // Nobody to ask, so a name that is taken is skipped.
        q.Enqueue(Req("m", "all"));
        await Settle(q);
        Assert.Equal("gone", Left("m"));
        Assert.All(q.Snapshot(), j => Assert.Equal((TransferState.Done, (string?)null), (j.State, j.Reason)));
        Assert.Equal("3", up ? TestServer.Shell($"cat {R("all")}/sub/deep/3") : File.ReadAllText(L(@"all\sub\deep\3")));

        Make("m");
        if (up) TestServer.Shell($"rm {R("all")}/1 {R("all")}/sub/deep/3"); else { File.Delete(L(@"all\1")); File.Delete(L(@"all\sub\deep\3")); }
        q.Enqueue(Req("m", "all"));
        await Settle(q);
        Assert.Equal("sub sub/2", Left("m"));   // Skipped, so it and its folder stay. "deep" became empty.
    }

    [Fact]
    public async Task Move_keeps_an_original_that_changed_during_the_copy()
    {
        File.WriteAllBytes(L("mv"), TestServer.Bytes(20_000_000));
        await using var q = Mover();
        bool touched = false;
        q.Changed += (_, j) => { if (!touched && j.BytesDone > 0) { touched = true; File.SetLastWriteTimeUtc(L("mv"), new(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc)); } };
        var id = q.Enqueue(new TransferRequest(TransferDirection.Upload, L("mv"), R("mv"), Move: true))[0];
        await Settle(q);
        Assert.Equal(TransferState.Done, q.Find(id)!.State);
        Assert.Contains("original kept", q.Find(id)!.Reason);
        Assert.True(File.Exists(L("mv")));
    }

    [Fact]
    public async Task Hidden_names_are_counted_and_links_to_folders_are_known()
    {
        var d = R("h");
        TestServer.Shell($"mkdir -p {d}/real && cd {d} && ln -s real to-folder && ln -s /nowhere dangling && touch ok \"$(printf 'a\\nb')\"");
        var source = new RemoteSource(server.Session, "");
        var (entries, hidden) = await source.ListCountingAsync(d);
        Assert.Equal((4, 1), (entries.Count, hidden));
        Assert.True(await source.IsFolderAsync(d + "/to-folder"));
        Assert.False(await source.IsFolderAsync(d + "/dangling"));
        Assert.False(await source.IsFolderAsync(d + "/ok"));
        Assert.Equal((0, true), ((await ((IFileSource)new LocalSource(new PermanentRemover())).ListCountingAsync(server.Local)).Hidden, await new LocalSource(new PermanentRemover()).IsFolderAsync(server.Local)));
        await Assert.ThrowsAsync<MacScpException>(() => new LocalSource(new PermanentRemover()).RemoveEmptyFolderAsync(L("not-there")));
    }

    [Theory]
    [InlineData(TransferDirection.Upload)]
    [InlineData(TransferDirection.Download)]
    public async Task Move_deletes_nothing_through_a_folder_that_was_swapped_for_a_link(TransferDirection direction)
    {
        bool up = direction == TransferDirection.Upload;
        // "sub" is swapped for a link to "victim", which has a file of the same name, size and time.
        var date = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var (folder, file) in new[] { (@"swap\sub", "f"), ("victim", "f") })
        {
            Directory.CreateDirectory(L(folder)); File.WriteAllBytes(Path.Combine(L(folder), file), TestServer.Bytes(8_000_000)); File.SetLastWriteTimeUtc(Path.Combine(L(folder), file), date);
            if (up) continue;
            var remote = R(folder.Replace('\\', '/'));
            TestServer.Shell($"mkdir -p {remote}");
            await server.Session.UploadAsync(Path.Combine(L(folder), file), remote + "/" + file);
        }
        await using var q = Mover();
        bool swapped = false;
        q.Changed += (_, j) =>
        {
            // The folder was read, its file has not started. Windows would not let go of a folder with an open file.
            if (swapped || j.Name != "sub" || j.State != TransferState.Done) return;
            swapped = true;
            if (up) { Directory.Move(L(@"swap\sub"), L("was-sub")); Junction.Create(L(@"swap\sub"), L("victim")); }
            else TestServer.Shell($"mv {R("swap")}/sub {R("was-sub")} && ln -s {R("victim")} {R("swap")}/sub");
        };
        q.Enqueue(up ? new TransferRequest(direction, L("swap"), R("swapped"), true, Move: true) : new(direction, L("swapped"), R("swap"), true, Move: true));
        await Settle(q);
        Assert.True(swapped);
        Assert.Equal("f", up ? string.Join(' ', Directory.GetFiles(L("victim")).Select(Path.GetFileName)) : TestServer.Shell($"ls {R("victim")}"));
        Assert.Contains(q.Snapshot(), j => j.State == TransferState.Failed && j.Reason!.Contains("was replaced"));
        Assert.Equal("", TestServer.Shell($"ls {R("swapped")}/sub 2>/dev/null || true"));
        Assert.False(File.Exists(L(@"swapped\sub\f")));
    }

    [Theory]
    [InlineData(TransferDirection.Upload)]
    [InlineData(TransferDirection.Download)]
    public async Task A_list_read_while_the_folder_was_swapped_for_a_link_is_not_used(TransferDirection direction)
    {
        bool up = direction == TransferDirection.Upload;
        // Whoever reads "picked" now gets the names of "other".
        foreach (var (folder, file) in new[] { ("picked", "mine"), ("other", "theirs") })
            if (up) { Directory.CreateDirectory(L(folder)); File.WriteAllText(Path.Combine(L(folder), file), file); }
            else TestServer.Shell($"mkdir {R(folder)} && printf {file} > {R(folder)}/{file}");
        int listed = 0;
        await using var q = new TransferQueue(_ => server.ConnectAsync(), retryDelay: TimeSpan.FromMilliseconds(100), remover: new OnlyInside(server.Local))
        {
            Listed = _ =>
            {
                listed++;
                if (up) { Directory.Move(L("picked"), L("was")); Junction.Create(L("picked"), L("other")); }
                else TestServer.Shell($"mv {R("picked")} {R("was")} && ln -s {R("other")} {R("picked")}");
            },
        };
        q.Enqueue(up ? Up(L("picked"), R("copy"), true) : Down(R("picked"), L("copy"), true) with { Move = true });   // A plain download may read what the server likes.
        await Settle(q);
        Assert.Equal(1, listed);
        // The folder itself fails, and not one name of the list gets into the queue.
        var job = Assert.Single(q.Snapshot());
        Assert.Equal(TransferState.Failed, job.State);
        Assert.Contains("was replaced", job.Reason);
        Assert.Equal("theirs mine", up ? $"{Path.GetFileName(Directory.GetFiles(L("other")).Single())} {Path.GetFileName(Directory.GetFiles(L("was")).Single())}" : TestServer.Shell($"echo $(ls {R("other")}) $(ls {R("was")})"));
    }

    [Fact]
    public async Task Names_that_differ_only_in_case_never_replace_each_other()
    {
        TestServer.Shell($"mkdir {R("case")} && cd {R("case")} && printf upper > A && printf lower > a");
        await using var q = new TransferQueue(_ => server.ConnectAsync(), policy: ConflictPolicy.Overwrite, remover: new OnlyInside(server.Local));
        q.Enqueue(new TransferRequest(TransferDirection.Download, L("case"), R("case"), true, Move: true));
        await Settle(q);
        Assert.Equal("upper", File.ReadAllText(L(@"case\A")));
        Assert.Equal("lower", TestServer.Shell($"cat {R("case")}/a"));
        Assert.Contains("upper and lower case", q.Snapshot().Single(j => j.State == TransferState.Skipped).Reason);
    }

    [Fact]
    public async Task Move_deletes_nothing_when_the_folder_is_swapped_after_the_copy_began()
    {
        TestServer.Shell($"mkdir {R("late")} {R("late-victim")} && head -c 8000000 /dev/zero | tee {R("late")}/f > {R("late-victim")}/f && touch -d 2020-01-01 {R("late")}/f {R("late-victim")}/f");
        await using var q = Mover();
        bool swapped = false;
        q.Changed += (_, j) =>
        {
            if (swapped || j.BytesDone == 0) return;
            swapped = true;
            TestServer.Shell($"mv {R("late")} {R("late-was")} && ln -s {R("late-victim")} {R("late")}");
        };
        // Picked by itself, not found inside a folder: this is guarded too.
        var id = q.Enqueue(new TransferRequest(TransferDirection.Download, L("late-f"), R("late") + "/f", Move: true))[0];
        await Settle(q);
        Assert.Equal(TransferState.Done, q.Find(id)!.State);
        Assert.Contains("folder was replaced", q.Find(id)!.Reason);
        Assert.Equal("f", TestServer.Shell($"ls {R("late-victim")}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_swapped_while_the_question_is_open_is_not_read(bool answerLater)
    {
        // Later: the question is cancelled, the folder swapped, and the job started again. The first attempt's folder counts.
        var name = answerLater ? "ask-later" : "ask";
        TestServer.Shell($"mkdir {R(name)} {R(name + "-victim")} && printf own > {R(name)}/f && printf other > {R(name + "-victim")}/f");
        File.WriteAllText(L(name + "-f"), "here");
        void Swap() => TestServer.Shell($"mv {R(name)} {R(name + "-was")} && ln -s {R(name + "-victim")} {R(name)}");
        var resolver = new Resolver((_, _) => { if (!answerLater) Swap(); return Task.FromResult(new ConflictDecision(answerLater ? ConflictAction.Cancel : ConflictAction.Overwrite)); });
        await using var q = new TransferQueue(_ => server.ConnectAsync(), resolver, remover: new OnlyInside(server.Local));
        var id = q.Enqueue(new TransferRequest(TransferDirection.Download, L(name + "-f"), R(name) + "/f", Move: true))[0];
        await Settle(q);
        if (answerLater)
        {
            Assert.Equal(TransferState.Cancelled, q.Find(id)!.State);
            Swap();
            q.Retry(id);
            await Settle(q);
        }
        Assert.Equal(TransferState.Failed, q.Find(id)!.State);
        Assert.Contains("was replaced", q.Find(id)!.Reason);
        Assert.Equal("here", File.ReadAllText(L(name + "-f")));
        Assert.Equal("other", TestServer.Shell($"cat {R(name + "-victim")}/f"));
        Assert.Single(resolver.Asked);
    }

    [Fact]
    public async Task A_plain_upload_does_not_read_a_folder_swapped_while_the_question_is_open()
    {
        foreach (var folder in new[] { "up-ask", "up-victim" }) { Directory.CreateDirectory(L(folder)); File.WriteAllText(Path.Combine(L(folder), "f"), folder); }
        TestServer.Shell($"printf there > {R("up-ask-f")}");
        var resolver = new Resolver((_, _) =>
        {
            Directory.Move(L("up-ask"), L("up-was")); Junction.Create(L("up-ask"), L("up-victim"));
            return Task.FromResult(new ConflictDecision(ConflictAction.Overwrite));
        });
        await using var q = Queue(resolver);
        var id = q.Enqueue(new TransferRequest(TransferDirection.Upload, L(@"up-ask\f"), R("up-ask-f")))[0];
        await Settle(q);
        Assert.Equal(TransferState.Failed, q.Find(id)!.State);
        Assert.Contains("was replaced", q.Find(id)!.Reason);
        Assert.Equal("there", TestServer.Shell($"cat {R("up-ask-f")}"));
    }

    [Fact]
    public async Task A_short_name_does_not_reach_another_file()
    {
        Directory.CreateDirectory(L("short"));
        var other = L(@"short\longfilename.txt");
        File.WriteAllText(other, "mine");
        TestServer.Shell($"mkdir {R("short")} && printf theirs > {R("short")}/LONGFI~1.TXT && printf plain > {R("short")}/a~1.txt");
        await using var q = Queue(policy: ConflictPolicy.Overwrite);
        q.Enqueue(Down(R("short"), L("short"), true));
        await Settle(q);
        // On a disk without short names both files simply exist.
        Assert.Equal("mine", File.ReadAllText(other));
        Assert.Equal("plain", File.ReadAllText(L(@"short\a~1.txt")));
        q.Enqueue(Down(R("short") + "/a~1.txt", L(@"short\a~1.txt")));   // Its own name, so replacing is fine.
        await Settle(q);
        Assert.Equal(TransferState.Done, q.Snapshot()[^1].State);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task A_folder_says_what_it_left_out(bool move)
    {
        var d = R("left" + move);
        TestServer.Shell($"mkdir {d} && printf 1 > {d}/ok && printf 2 > \"$(printf '{d}/bad\\nname')\"");
        await using var q = Mover();
        var id = q.Enqueue(new TransferRequest(TransferDirection.Download, L("left" + move), d, true, move))[0];
        await Settle(q);
        Assert.Equal(TransferState.Done, q.Find(id)!.State);
        Assert.StartsWith("1 left out", q.Find(id)!.Reason);
        Assert.Equal("2", TestServer.Shell($"cat {d}/bad*"));
    }

    [Fact]
    public async Task A_transfer_that_gets_further_each_time_is_not_given_up()
    {
        using var proxy = new CuttableProxy();
        var data = TestServer.Bytes(50_000_000);
        File.WriteAllBytes(L("far"), data);
        await using var q = Queue(connect: Through(server, proxy), workers: 1);
        long mark = 0; int cuts = 0;
        q.Changed += (_, j) => { if (cuts < 4 && j.BytesDone > mark + 6_000_000) { mark = j.BytesDone; cuts++; ThreadPool.QueueUserWorkItem(_ => proxy.Cut()); } };
        var id = q.Enqueue(Up(L("far"), R("far")))[0];
        await Settle(q);
        Assert.Equal((4, TransferState.Done), (cuts, q.Find(id)!.State));   // Two tries in a row are the limit.
        await server.Session.DownloadAsync(R("far"), L("far-back"));
        Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(L("far-back"))));
    }

    [Theory]
    [InlineData(ErrorKind.ConnectionFailed, 3)] [InlineData(ErrorKind.AuthenticationFailed, 1)]
    public async Task Without_a_connection_the_other_jobs_wait(ErrorKind kind, int most)
    {
        int calls = 0; bool up = false;
        for (int i = 0; i < 6; i++) File.WriteAllText(L("w" + i), "x");
        await using var q = Queue(connect: _ => { Interlocked.Increment(ref calls); return up ? server.ConnectAsync() : throw new MacScpException(kind, "away"); }, workers: 1);
        q.Enqueue(Enumerable.Range(0, 6).Select(i => Up(L("w" + i), R($"{kind}{i}"))));
        await Settle(q);
        Assert.Equal(most, calls);
        Assert.Equal([TransferState.Failed, .. Enumerable.Repeat(TransferState.Paused, 5)], q.Snapshot().Select(j => j.State));
        Assert.All(q.Snapshot(), j => Assert.Equal("away", j.Reason));
        up = true;
        foreach (var j in q.Snapshot()) { q.Resume(j.Id); q.Retry(j.Id); }
        await Settle(q);
        Assert.All(q.Snapshot(), j => Assert.Equal((TransferState.Done, (string?)null), (j.State, j.Reason)));
    }

    [Fact]
    public async Task A_server_that_takes_one_session_only_still_gets_everything()
    {
        int calls = 0;
        await using var q = Queue(connect: _ => Interlocked.Increment(ref calls) == 1 ? server.ConnectAsync() : throw new MacScpException(ErrorKind.AuthenticationFailed, "one is enough"));
        File.WriteAllBytes(L("one"), TestServer.Bytes(20_000_000));
        q.Enqueue(Enumerable.Range(0, 6).Select(i => Up(L("one"), R("one" + i))));
        await Settle(q);
        Assert.All(q.Snapshot(), j => Assert.Equal((TransferState.Done, (string?)null), (j.State, j.Reason)));
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(false, 1)] [InlineData(true, 2)]
    public async Task The_answer_overwrite_holds_after_a_cut_unless_the_file_changed(bool changed, int asked)
    {
        using var proxy = new CuttableProxy();
        File.WriteAllBytes(L("ans"), TestServer.Bytes(30_000_000));
        var remote = R("ans" + changed);
        TestServer.Shell($"printf old > {remote}");
        var resolver = new Resolver(ConflictAction.Overwrite);
        await using var q = Queue(resolver, Through(server, proxy), workers: 1);
        bool cut = false;
        q.Changed += (_, j) =>
        {
            if (cut || j.BytesDone < 3_000_000) return;
            cut = true;
            if (changed) TestServer.Shell($"printf newer > {remote}");
            ThreadPool.QueueUserWorkItem(_ => proxy.Cut());
        };
        var id = q.Enqueue(Up(L("ans"), remote))[0];
        await Settle(q);
        Assert.Equal((TransferState.Done, 2), (q.Find(id)!.State, q.Find(id)!.Attempts));
        Assert.Equal(asked, resolver.Asked.Count);
    }

    [Fact]
    public async Task Cancel_for_all_ends_the_batch_and_nothing_else()
    {
        for (int i = 0; i < 5; i++) { if (i != 4) Remote("ca" + i, "old"); File.WriteAllText(L("ca" + i), "new"); }   // The last one is not in the way of anything.
        Remote("other", "old");
        var resolver = new Resolver(ConflictAction.Cancel, all: true);
        await using var q = Queue(resolver, workers: 1);
        var ids = q.Enqueue(Enumerable.Range(0, 5).Select(i => Up(L("ca" + i), R("ca" + i))));
        var free = q.Enqueue(Up(L("ca0"), R("free")))[0];
        await Settle(q);
        Assert.Single(resolver.Asked);
        Assert.All(ids, id => Assert.Equal(TransferState.Cancelled, q.Find(id)!.State));
        Assert.Equal(TransferState.Done, q.Find(free)!.State);
        q.Retry(ids[3]);   // Started again by hand, so the question comes again.
        await Settle(q);
        Assert.Equal(2, resolver.Asked.Count);
    }

    [Theory]
    [InlineData(TransferDirection.Upload)]
    [InlineData(TransferDirection.Download)]
    public async Task Two_copies_of_one_long_name_do_not_share_a_part_file(TransferDirection direction)
    {
        // Names this long are cut to make room for the ending of the part file, and " (2)" and " (3)" go with it.
        bool up = direction == TransferDirection.Upload;
        string name = new string('n', 240) + ".bin", local = L("long"), remote = R("long");
        foreach (var d in new[] { "src", "dst" }) Directory.CreateDirectory(Path.Combine(local, d));
        TestServer.Shell($"mkdir -p {remote}/src {remote}/dst");
        var data = TestServer.Bytes(30_000_000);
        File.WriteAllBytes(Path.Combine(local, "src", name), data); File.WriteAllText(L("tick"), "t");
        if (up) TestServer.Shell($"printf old > {remote}/dst/{name}");
        else { await server.Session.UploadAsync(Path.Combine(local, "src", name), $"{remote}/src/{name}", partId: "0123456789ab"); File.WriteAllText(Path.Combine(local, "dst", name), "old"); }
        await using var q = Queue(policy: ConflictPolicy.KeepBoth);
        var request = up ? Up(Path.Combine(local, "src", name), $"{remote}/dst/{name}") : Down($"{remote}/src/{name}", Path.Combine(local, "dst", name));
        Guid first = default; int woke = 0;
        // The end of another job wakes the second worker while the first copy runs.
        q.Changed += (_, j) => { if (j.Id == first && j.DestinationName is not null && Interlocked.Exchange(ref woke, 1) == 0) ThreadPool.QueueUserWorkItem(_ => q.Enqueue(Up(L("tick"), R("tick")))); };
        first = q.Enqueue(request)[0];
        q.Enqueue(request);
        await Settle(q);
        Assert.All(q.Snapshot(), j => Assert.True(j.State == TransferState.Done, $"{j.State} {j.Reason}"));
        var copies = q.Snapshot().Where(j => j.DestinationName is not null).Select(j => j.DestinationName!).ToList();
        Assert.Equal(2, copies.Distinct().Count());
        foreach (var c in copies)
            Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data)), up ? TestServer.Shell($"sha256sum '{remote}/dst/{c}'").Split(' ')[0] : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(local, "dst", c)))));
    }

    [Fact]
    public async Task A_second_login_refused_late_does_not_fail_a_small_file()
    {
        int calls = 0;
        // The first session is closed again by the time the server says no to the second.
        await using var q = Queue(connect: async ct =>
        {
            if (Interlocked.Increment(ref calls) != 2) return await server.ConnectAsync();
            await Task.Delay(1000, ct);
            throw new MacScpException(ErrorKind.AuthenticationFailed, "one is enough");
        });
        File.WriteAllText(L("a"), "a"); File.WriteAllText(L("b"), "b");
        q.Enqueue(Up(L("a"), R("a")), Up(L("b"), R("b")));
        await Settle(q);
        Assert.All(q.Snapshot(), j => Assert.True(j.State == TransferState.Done, $"{j.State} {j.Reason}"));
    }

    [Fact]
    public async Task Refused_connections_are_not_repeated_for_each_waiting_job()
    {
        int calls = 0;
        await using var q = Queue(connect: _ => Interlocked.Increment(ref calls) == 1 ? server.ConnectAsync() : throw new MacScpException(ErrorKind.ConnectionFailed, "refused"));
        File.WriteAllBytes(L("big"), TestServer.Bytes(40_000_000)); File.WriteAllText(L("s"), "s");
        q.Enqueue([Up(L("big"), R("big")), .. Enumerable.Range(0, 60).Select(i => Up(L("s"), R("s" + i)))]);
        await Settle(q);
        Assert.All(q.Snapshot(), j => Assert.True(j.State == TransferState.Done, $"{j.State} {j.Reason}"));
        Assert.InRange(calls, 1, 6);
    }

    [Fact]
    public async Task A_job_that_a_worker_without_a_connection_hands_back_has_all_its_retries()
    {
        using var proxy = new CuttableProxy();
        var through = Through(server, proxy); var open = new TaskCompletionSource();
        int calls = 0;
        File.WriteAllText(L("first"), "1"); File.WriteAllText(L("second"), "2");
        await using var q = Queue(connect: async ct =>
        {
            int call = Interlocked.Increment(ref calls);
            if (call == 1) await open.Task.WaitAsync(ct);   // Nobody has a connection until the other worker has given up.
            else if (call <= 4) throw new MacScpException(ErrorKind.ConnectionFailed, "refused");
            return await through(ct);
        });
        TransferJob? waits = null; bool cut = false;
        q.Changed += (_, j) =>
        {
            if (j.State == TransferState.Queued && j.Attempts == 3) { waits = j; open.TrySetResult(); }
            if (j.Id == waits?.Id && j.State == TransferState.Running && j.Attempts == 4 && !cut) { cut = true; proxy.Cut(); }
        };
        q.Enqueue([Up(L("first"), R("first")), Up(L("second"), R("second"))]);
        await Settle(q);
        Assert.True(cut);
        Assert.Equal((TransferState.Done, 5), (q.Find(waits!.Id)!.State, q.Find(waits.Id)!.Attempts));
        Assert.Equal("12", TestServer.Shell($"cat {R("first")} {R("second")}"));
    }

    [Fact]
    public async Task Both_workers_are_back_after_an_outage()
    {
        bool up = false; int most = 0;
        File.WriteAllBytes(L("w"), TestServer.Bytes(10_000_000));
        await using var q = Queue(connect: async ct => { await Task.Delay(50, ct); return up ? await server.ConnectAsync() : throw new MacScpException(ErrorKind.ConnectionFailed, "away"); });
        q.Changed += (_, _) => most = Math.Max(most, q.Snapshot().Count(j => j.State == TransferState.Running));
        q.Enqueue(Enumerable.Range(0, 6).Select(i => Up(L("w"), R("w" + i))));
        await Settle(q);
        Assert.DoesNotContain(q.Snapshot(), j => j.State == TransferState.Done);
        (up, most) = (true, 0);
        foreach (var j in q.Snapshot()) { q.Resume(j.Id); q.Retry(j.Id); }
        await Settle(q);
        Assert.All(q.Snapshot(), j => Assert.Equal(TransferState.Done, j.State));
        Assert.Equal(2, most);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_for_all_holds_for_a_folder_that_is_being_read(bool link)
    {
        const int n = 800; int slow = 40;
        File.WriteAllText(L("c"), "new"); Remote("c", "old");
        if (link) TestServer.Shell($"cd {server.Remote} && mv {_id}-c {_id}-goal && ln -s {_id}-goal {_id}-c");
        for (int i = 0; i < n; i++) { Directory.CreateDirectory(Path.Combine(L("t"), $"{i}")); File.WriteAllText(Path.Combine(L("t"), $"{i}", "f"), "x"); }
        bool answered = false;
        await using var q = Queue(new Resolver(async (_, _) => { await Task.Delay(100); return new(ConflictAction.Cancel, true); }));
        var late = new ConcurrentQueue<string>();
        q.Changed += (c, j) => { if (c == TransferChange.Changed && j.State == TransferState.Cancelled) { answered = true; if (slow-- > 0) Thread.Sleep(1); } if (answered && c == TransferChange.Added && j.State == TransferState.Queued) late.Enqueue(j.Name); };
        // Those for the same file wait for the answer and are cancelled first. Meanwhile the other worker finishes folders.
        q.Enqueue([.. Enumerable.Repeat(Up(L("c"), R("c")), 40), .. Enumerable.Range(0, n).Select(i => Up(Path.Combine(L("t"), $"{i}"), R("d" + i), true))]);
        await Settle(q);
        Assert.True(answered);
        Assert.Empty(late);
    }
}

/// <summary>What happens to a file that is already at the destination, or was.</summary>
public sealed class ReplaceQueueTests(TestServer server) : QueueTestBase(server), IClassFixture<TestServer>
{
    [Theory]
    [InlineData(TransferDirection.Upload, ConflictAction.Skip)] [InlineData(TransferDirection.Upload, ConflictAction.KeepBoth)] [InlineData(TransferDirection.Upload, ConflictAction.Overwrite)]
    [InlineData(TransferDirection.Download, ConflictAction.Skip)] [InlineData(TransferDirection.Download, ConflictAction.KeepBoth)] [InlineData(TransferDirection.Download, ConflictAction.Overwrite)]
    public async Task A_target_that_changes_during_the_transfer_is_asked_about_again(TransferDirection direction, ConflictAction second)
    {
        var name = $"chg-{direction}-{second}";
        bool up = direction == TransferDirection.Upload;
        string l = L(name), r = R(name);
        if (up) { File.WriteAllBytes(l, TestServer.Bytes(20_000_000)); TestServer.Shell($"printf old > {r}"); }
        else { TestServer.Shell($"head -c 20000000 /dev/urandom > {r}"); File.WriteAllText(l, "old"); }
        int asked = 0;
        var resolver = new Resolver((_, _) => Task.FromResult(new ConflictDecision(++asked == 1 ? ConflictAction.Overwrite : second)));
        await using var q = Queue(resolver, workers: 1);
        bool changed = false;
        q.Changed += (_, j) =>
        {
            if (changed || j.BytesDone < 1_000_000) return;
            changed = true;
            if (up) TestServer.Shell($"printf 'work of someone' > {r}"); else File.WriteAllText(l, "work of someone");
        };
        var id = q.Enqueue(up ? Up(l, r) : Down(r, l))[0];
        await Settle(q);
        Assert.Equal([3L, 15L], resolver.Asked.Select(a => a.DestinationSize));
        var job = q.Find(id)!;
        Assert.Equal((second == ConflictAction.Skip ? TransferState.Skipped : TransferState.Done, second == ConflictAction.KeepBoth ? $"{_id}-{name} (2)" : null), (job.State, job.DestinationName));
        var there = up ? TestServer.Shell($"cd {server.Remote}; stat -c '%s %n' {_id}-{name}*").Split('\n') : [.. Directory.GetFiles(server.Local, $"{_id}-{name}*").Select(f => $"{new FileInfo(f).Length} {Path.GetFileName(f)}")];
        Assert.Equal(second switch   // And no part file of what nobody wants any more.
        {
            ConflictAction.Skip => [$"15 {_id}-{name}"],
            ConflictAction.KeepBoth => [$"15 {_id}-{name}", $"20000000 {_id}-{name} (2)"],
            _ => new[] { $"20000000 {_id}-{name}" },
        }, there.Order(StringComparer.Ordinal).OrderBy(t => t.Length));
    }

    [Fact]
    public async Task A_target_that_never_stops_changing_is_left_alone()
    {
        File.WriteAllText(L("busy"), "mine"); Remote("busy", "x");
        int n = 0;
        var resolver = new Resolver((_, _) => { TestServer.Shell($"printf {new string('y', ++n + 1)} > {R("busy")}"); return Task.FromResult(new ConflictDecision(ConflictAction.Overwrite)); });
        await using var q = Queue(resolver);
        var id = q.Enqueue(Up(L("busy"), R("busy")))[0];
        await Settle(q);
        Assert.Equal((TransferState.Failed, 3), (q.Find(id)!.State, n));
        Assert.Contains("changes all the time", q.Find(id)!.Reason);
        Assert.Equal("yyyy", TestServer.Shell($"cat {R("busy")}"));
    }

    [Theory]
    [InlineData(ConflictAction.Skip)] [InlineData(ConflictAction.KeepBoth)]
    public async Task An_answer_for_the_rest_leaves_alone_what_was_agreed_to_before(ConflictAction answer)
    {
        foreach (var n in "abc") { Remote($"ag{n}", "1"); File.WriteAllText(L($"ag{n}"), "mine"); }
        var requests = new List<TransferRequest>();
        foreach (var n in "abc") requests.Add(Up(L($"ag{n}"), R($"ag{n}")) with { Replaces = FileStamp.Of((await server.Session.FindAsync(R($"ag{n}")))!) });
        Remote("aga", "changed");
        var resolver = new Resolver(answer, all: true);
        await using var q = Queue(resolver, workers: 1);
        q.Enqueue(requests);
        await Settle(q);
        Assert.Single(resolver.Asked);
        Assert.Equal("changed mine mine", TestServer.Shell($"echo $(cat {R("aga")}) $(cat {R("agb")}) $(cat {R("agc")})"));
    }

    [Fact]
    public async Task A_folder_that_is_there_in_another_case_is_the_folder()
    {
        var top = Directory.CreateDirectory(L("case")).FullName;
        Directory.CreateDirectory(Path.Combine(top, "Docs", "Sub"));
        TestServer.Shell($"mkdir -p {R("case")}/docs/sub; printf 1 > {R("case")}/docs/x; printf 2 > {R("case")}/docs/sub/y");
        await using var q = Queue();
        q.Enqueue(Down(R("case") + "/docs", Path.Combine(top, "docs"), true) with { TargetFolder = await new LocalSource(new PermanentRemover()).RealFolderAsync(top) });
        await Settle(q);
        Assert.All(q.Snapshot(), j => Assert.Equal((TransferState.Done, (string?)null), (j.State, j.Reason)));
        Assert.Equal("12", File.ReadAllText(Path.Combine(top, "Docs", "x")) + File.ReadAllText(Path.Combine(top, "Docs", "Sub", "y")));
        Assert.Equal(["Docs"], new DirectoryInfo(top).EnumerateFileSystemInfos().Select(f => f.Name));
    }

    [Fact]
    public async Task An_upload_in_place_of_a_file_that_has_gone_gets_its_rights_and_tells_what_is_there_now()
    {
        File.WriteAllText(L("gone"), "secret"); Remote("gone", "1");
        TestServer.Shell($"chgrp team {R("gone")}; chmod 640 {R("gone")}");
        var was = (await server.Session.FindAsync(R("gone")))!;
        TestServer.Shell($"rm {R("gone")}");
        await using var q = Queue();
        var id = q.Enqueue(Up(L("gone"), R("gone")) with { Replaces = FileStamp.Of(was), Like = was })[0];
        await Settle(q);
        Assert.Equal("640 team", TestServer.Shell($"stat -c '%a %G' {R("gone")}"));
        Assert.Equal(FileStamp.Of((await server.Session.FindAsync(R("gone")))!), q.Find(id)!.Arrived);
    }

    [Theory]
    [InlineData("600", "600", false)] [InlineData("660", "600", false)] [InlineData("777", "644", false)]
    [InlineData("600", "600", true)] [InlineData("660", "600", true)]
    public async Task A_copy_beside_the_old_file_is_ours_and_not_open_to_more_people(string was, string mode, bool cut)
    {
        var name = $"beside{was}{cut}";
        using var proxy = new CuttableProxy();
        File.WriteAllBytes(L(name), TestServer.Bytes(cut ? 30_000_000 : 3)); Remote(name, "old"); TestServer.Shell($"chgrp team {R(name)}; chmod {was} {R(name)}");
        await using var q = Queue(new Resolver(ConflictAction.KeepBoth), Through(server, proxy), workers: 1);
        bool done = !cut;
        q.Changed += (_, j) => { if (!done && j.BytesDone > 3_000_000) { done = true; ThreadPool.QueueUserWorkItem(_ => proxy.Cut()); } };
        var id = q.Enqueue(Up(L(name), R(name)))[0];
        await Settle(q);
        Assert.Equal((TransferState.Done, cut ? 2 : 1), (q.Find(id)!.State, q.Find(id)!.Attempts));
        Assert.Equal($"{was} team|{mode} tester", TestServer.Shell($"stat -c '%a %G' {R(name)}; stat -c '%a %G' '{R(name)} (2)'").Replace('\n', '|'));
    }

    [Fact]
    public async Task A_second_try_gives_the_rights_of_the_file_that_the_first_one_saw()
    {
        using var proxy = new CuttableProxy();
        File.WriteAllBytes(L("again"), TestServer.Bytes(30_000_000)); Remote("again", "old"); TestServer.Shell($"chmod 600 {R("again")}");
        await using var q = Queue(new Resolver(ConflictAction.Overwrite), Through(server, proxy), workers: 1);
        bool cut = false;
        q.Changed += (_, j) =>
        {
            if (cut || j.BytesDone < 3_000_000) return;
            cut = true;
            TestServer.Shell($"rm {R("again")}");
            ThreadPool.QueueUserWorkItem(_ => proxy.Cut());
        };
        var id = q.Enqueue(Up(L("again"), R("again")))[0];
        await Settle(q);
        Assert.Equal((TransferState.Done, 2), (q.Find(id)!.State, q.Find(id)!.Attempts));
        Assert.Equal("600", TestServer.Shell($"stat -c %a {R("again")}"));
    }
}
