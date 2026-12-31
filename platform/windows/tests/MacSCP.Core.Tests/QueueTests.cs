using System.Collections.Concurrent;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Tests;

public sealed class QueueTests(TestServer server) : IClassFixture<TestServer>
{
    private const string Part = SftpSession.PartSuffix;
    private readonly string _id = Guid.NewGuid().ToString("N")[..8];
    private string R(string n) => $"{server.Remote}/{_id}-{n}";
    private string L(string n) => Path.Combine(server.Local, $"{_id}-{n}");
    private static TransferRequest Up(string l, string r, bool dir = false) => new(TransferDirection.Upload, l, r, dir);
    private static TransferRequest Down(string r, string l, bool dir = false) => new(TransferDirection.Download, l, r, dir);

    private sealed class Resolver(Func<ConflictInfo, CancellationToken, Task<ConflictDecision>> answer) : IConflictResolver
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

    private TransferQueue Queue(IConflictResolver? resolver = null, SessionFactory? connect = null, ConflictPolicy policy = ConflictPolicy.Ask, int workers = 2) =>
        new(connect ?? (_ => server.ConnectAsync()), resolver, policy, workers, retryDelay: TimeSpan.FromMilliseconds(100));

    private static async Task Settle(TransferQueue q)
    {
        await q.WaitUntilIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0, q.RefusedTransitions);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 1000 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), "condition not reached");
    }

    private void Remote(string name, string text) => TestServer.Shell($"printf '{text}' > '{R(name)}'");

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
    public async Task Questions_come_one_at_a_time_and_apply_to_all_ends_them()
    {
        for (int i = 0; i < 4; i++) { Remote("q" + i, "new"); File.WriteAllText(L("q" + i), "old"); }
        var resolver = new Resolver(async (_, _) => { await Task.Delay(200); return new(ConflictAction.Overwrite, true); });
        await using var q = Queue(resolver);
        q.Enqueue(Enumerable.Range(0, 4).Select(i => Down(R("q" + i), L("q" + i))));
        await Settle(q);
        Assert.Single(resolver.Asked);
        Assert.Equal(1, resolver.MaxAtOnce);
        Assert.Equal(ConflictPolicy.Overwrite, q.Policy);
        Assert.All(Enumerable.Range(0, 4), i => Assert.Equal("new", File.ReadAllText(L("q" + i))));
    }

    [Fact]
    public async Task Names_that_differ_only_in_case_are_a_clash_not_a_silent_overwrite()
    {
        TestServer.Shell($"mkdir {R("case")} && cd {R("case")} && printf upper > README && printf lower > readme");
        var resolver = new Resolver(ConflictAction.KeepBoth);
        await using var q = Queue(resolver, workers: 1);
        q.Enqueue(Down(R("case"), L("case"), true));
        await Settle(q);
        Assert.Single(resolver.Asked);
        Assert.Equal(["lower", "upper"], Directory.GetFiles(L("case")).Select(File.ReadAllText).Order());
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
    private static SessionFactory Through(TestServer server, CuttableProxy proxy) => async ct =>
    {
        var s = new SftpSession(server.Settings() with { Port = proxy.Port, OperationTimeout = TimeSpan.FromSeconds(5) });
        await s.ConnectAsync(ct);
        return s;
    };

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
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(20));
        q.Pause(id);
        await Settle(q);
        Assert.Equal(TransferState.Paused, q.Find(id)!.State);
        var part = await server.Session.FindAsync(R("big") + Part);
        Assert.InRange(part!.Size, 4_000_000, 59_999_999);
        Assert.False(q.Remove(Guid.NewGuid()));

        q.Retry(id);   // only Resume restarts a paused job
        Assert.Equal(TransferState.Paused, q.Find(id)!.State);
        q.Cancel(id);
        Assert.Equal(TransferState.Cancelled, q.Find(id)!.State);
        starts.Clear();
        q.Retry(id);
        await Settle(q);
        Assert.Equal(TransferState.Done, q.Find(id)!.State);
        Assert.True(starts.Where(b => b > 0).Min() >= part.Size - SftpSession.Window * SftpSession.ChunkSize, "restarted from zero");
        await server.Session.DownloadAsync(R("big"), L("back"));
        Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(L("back"))));
        Assert.True(q.Remove(id));
    }

    [Fact]
    public async Task Changed_source_restarts_instead_of_mixing_versions()
    {
        File.WriteAllBytes(L("p"), TestServer.Bytes(1_000_000, 1));
        TestServer.Shell($"head -c 900000 /dev/zero > {R("p")}{Part}; chmod 600 {R("p")}{Part}; touch -d '2020-01-01 00:00:00' {R("p")}{Part}");
        await using var q = Queue();
        q.Enqueue(Up(L("p"), R("p")));
        await Settle(q);
        await server.Session.DownloadAsync(R("p"), L("p-back"));
        Assert.Equal(File.ReadAllBytes(L("p")), File.ReadAllBytes(L("p-back")));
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
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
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
}
