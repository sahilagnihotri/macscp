using MacSCP.Core.Files;
using MacSCP.Core.Sync;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Tests;

public sealed class SyncTests(TestServer server) : IClassFixture<TestServer>
{
    private readonly string _id = Guid.NewGuid().ToString("N")[..8];
    private readonly RecordingRemover _recorder = new();
    private string L => Path.Combine(server.Local, _id);
    private string R => $"{server.Remote}/{_id}";
    private LocalSource Local => new(new PermanentRemover());
    private RemoteSource Remote => new(server.Session, "x");

    private void Here(string path, string text, int day = 1)
    {
        var p = Path.Combine(L, path); Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text); File.SetLastWriteTimeUtc(p, new(2024, 1, day, 0, 0, 0, DateTimeKind.Utc));
    }
    private static string There(string path, string text, int day = 1) => $"mkdir -p \"$(dirname '{path}')\" && printf '{text}' > '{path}' && touch -d '2024-01-{day:00} 00:00:00' '{path}'";
    private void Server(params string[] commands) => TestServer.Shell($"mkdir -p {R} && cd {R} && " + string.Join(" && ", commands));

    private Task<IReadOnlyList<SyncItem>> Compare(SyncDirection direction, bool delete = false, bool subfolders = true)
    {
        Directory.CreateDirectory(L);
        return FolderSync.CompareAsync(Local, Remote, L, R, new(direction, delete, subfolders));
    }
    private static string[] Short(IEnumerable<SyncItem> items) => [.. items.Select(i => $"{i.Path} {i.Action}{(i.Suggested ? "" : " no")}")];

    private async Task Run(IEnumerable<SyncItem> items)
    {
        await using var q = new TransferQueue(_ => server.ConnectAsync(), null, ConflictPolicy.Ask, 2);
        q.Enqueue(FolderSync.Transfers(items));
        await q.WaitUntilIdleAsync().WaitAsync(TimeSpan.FromSeconds(90));
        Assert.All(q.Snapshot(), j => Assert.True(j.State == TransferState.Done, $"{j.Name}: {j.State} {j.Reason}"));
    }

    private void Mixed()
    {
        Here("same", "s"); Here("mine", "m"); Here("newer", "new", 5); Here("older", "o"); Here("size", "long"); Here(@"sub\deep\x", "x"); Here(@"sub\both", "b", 3); Here(@"minefolder\in", "i");
        Server(There("same", "s"), There("yours", "y"), There("newer", "n"), There("older", "old", 5), There("size", "s"), There("sub/both", "a"), There("sub/yours", "y"), There("yourfolder/in", "i"));
    }

    [Theory]
    [InlineData(SyncDirection.ToServer, false, true, "mine Upload|minefolder Upload|newer Upload|older Upload no|size Upload no|sub/both Upload|sub/deep Upload")]
    [InlineData(SyncDirection.ToServer, true, true, "mine Upload|minefolder Upload|newer Upload|older Upload no|size Upload no|sub/both Upload|sub/deep Upload|sub/yours DeleteOnServer|yourfolder DeleteOnServer|yours DeleteOnServer")]
    [InlineData(SyncDirection.ToServer, true, false, "mine Upload|newer Upload|older Upload no|size Upload no|yours DeleteOnServer")]
    [InlineData(SyncDirection.ToThisPc, false, true, "newer Download no|older Download|size Download no|sub/both Download no|sub/yours Download|yourfolder Download|yours Download")]
    [InlineData(SyncDirection.ToThisPc, true, true, "mine DeleteHere|minefolder DeleteHere|newer Download no|older Download|size Download no|sub/both Download no|sub/deep DeleteHere|sub/yours Download|yourfolder Download|yours Download")]
    [InlineData(SyncDirection.Both, true, true, "mine Upload|minefolder Upload|newer Upload|older Download|size Nothing no|sub/both Upload|sub/deep Upload|sub/yours Download|yourfolder Download|yours Download")]
    public async Task Finds_what_differs(SyncDirection direction, bool delete, bool subfolders, string expected)
    {
        Mixed();
        Assert.Equal(expected.Split('|'), Short(await Compare(direction, delete, subfolders)));
    }

    [Fact]
    public async Task Both_ways_makes_the_folders_equal_and_a_second_comparison_finds_nothing()
    {
        Mixed(); File.Delete(Path.Combine(L, "size"));
        await Run(await Compare(SyncDirection.Both));
        Assert.Empty(await Compare(SyncDirection.Both));
        Assert.Equal("new b x i", TestServer.Shell($"cd {R} && echo $(cat newer) $(cat sub/both) $(cat sub/deep/x) $(cat minefolder/in)"));
        Assert.Equal(["old", "y", "s"], new[] { "older", "yours", "size" }.Select(n => File.ReadAllText(Path.Combine(L, n))));
    }

    [Fact]
    public async Task What_is_inside_a_copied_folder_stays_inside_it()
    {
        Here(@"up\deep\x", "x"); Server(There("down/deep/y", "y"));
        await using var q = new TransferQueue(_ => server.ConnectAsync(), null, ConflictPolicy.Ask, 2);
        q.Enqueue(FolderSync.Transfers(await Compare(SyncDirection.Both)));
        await q.WaitUntilIdleAsync().WaitAsync(TimeSpan.FromSeconds(90));
        string? Around(string name, string top) => q.Snapshot().Single(j => j.Name == name && j.Request.RemotePath.StartsWith($"{R}/{top}", StringComparison.Ordinal)).Request.TargetFolder;
        var here = await Local.RealFolderAsync(L, default);
        Assert.Equal([R, R + "/up", R + "/up/deep"], new[] { "up", "up/deep", "x" }.Select(n => Around(n.Split('/')[^1], "up")));
        Assert.Equal([here, here + @"\down", here + @"\down\deep"], new[] { "down", "deep", "y" }.Select(n => Around(n, "down")));
    }

    [Theory]
    [InlineData(SyncDirection.ToServer)]
    [InlineData(SyncDirection.ToThisPc)]
    public async Task Nothing_is_written_when_the_folder_became_a_link_since_the_comparison(SyncDirection direction)
    {
        Here(@"in\f", "mine", 5); Here(@"in\folder\x", "x"); Server(There("in/f", "yours", 9), There("in/tree/x", "x"));
        var items = await Compare(direction);
        Assert.Equal(2, items.Count(i => i.Action != SyncAction.Nothing));
        if (direction == SyncDirection.ToServer) Server("mv in was", "mkdir other", "ln -s other in");
        else { Directory.Move(Path.Combine(L, "in"), Path.Combine(L, "was")); Junction.Create(Path.Combine(L, "in"), Directory.CreateDirectory(Path.Combine(L, "other")).FullName); }
        await using var q = new TransferQueue(_ => server.ConnectAsync(), null, ConflictPolicy.Overwrite, 2);
        q.Enqueue(FolderSync.Transfers(items));
        await q.WaitUntilIdleAsync().WaitAsync(TimeSpan.FromSeconds(90));
        Assert.All(q.Snapshot(), j => Assert.True(j.State == TransferState.Failed && j.Reason!.Contains("replaced"), $"{j.Name}: {j.State} {j.Reason}"));
        if (direction == SyncDirection.ToServer) Assert.Equal("", TestServer.Shell($"ls -A {R}/other"));
        else Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(L, "other")));
    }

    [Fact]
    public async Task A_file_changed_since_the_comparison_is_not_replaced()
    {
        Here("f", "mine", 5); Server(There("f", "a"));
        var items = await Compare(SyncDirection.ToServer);
        Server(There("f", "changed", 6));
        await using var q = new TransferQueue(_ => server.ConnectAsync(), null, ConflictPolicy.Ask, 2);
        q.Enqueue(FolderSync.Transfers(items));
        await q.WaitUntilIdleAsync().WaitAsync(TimeSpan.FromSeconds(90));
        Assert.Equal(TransferState.Skipped, Assert.Single(q.Snapshot()).State);
        Assert.Equal("changed", TestServer.Shell($"cat {R}/f"));
    }

    [Fact]
    public async Task Links_unusable_names_and_clashes_are_told_and_left_alone()
    {
        Here("clash", "c"); Here("kind", "k"); Here("link", "l"); Directory.CreateDirectory(Path.Combine(L, "target")); Junction.Create(Path.Combine(L, "junction"), Path.Combine(L, "target"));
        Server("touch clash CLASH 'a:b' x.macscp-part \"$(printf 'x\\ny')\"", "mkdir kind target", "ln -s /etc link", "ln -s /etc other");
        foreach (var direction in Enum.GetValues<SyncDirection>())
        {
            var items = await Compare(direction, delete: true);
            var told = items.Where(i => i.Action == SyncAction.Nothing).Select(i => i.Path).ToList();
            Assert.Superset(new HashSet<string> { "", "junction", "kind", "link", "other" }, told.ToHashSet());
            Assert.Contains(told, p => p.Equals("clash", StringComparison.OrdinalIgnoreCase));
            if (direction == SyncDirection.ToServer) Assert.Equal(["a:b DeleteOnServer no"], Short(items.Where(i => i.Action != SyncAction.Nothing)));
            else { Assert.Contains("a:b", told); Assert.DoesNotContain(items, i => i.Action != SyncAction.Nothing); }
        }
    }

    [Fact]
    public async Task A_folder_that_cannot_be_read_is_not_taken_for_an_empty_one()
    {
        Here(@"closed\mine", "m"); Here("ok", "o"); Server("mkdir closed", "chmod 0 closed");
        try { Assert.Equal(["closed Nothing no", "ok DeleteHere"], Short(await Compare(SyncDirection.ToThisPc, delete: true))); }
        finally { Server("chmod 700 closed"); }
        await Expect.Error(ErrorKind.NoSuchFile, () => FolderSync.CompareAsync(Local, Remote, L, R + "/none", new(SyncDirection.ToThisPc, true)));
        await Expect.Error(ErrorKind.NoSuchFile, () => FolderSync.CompareAsync(Local, Remote, L + "none", R, new(SyncDirection.ToServer, true)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_folder_swapped_for_a_link_during_the_comparison_is_told(bool here)
    {
        Here(@"sub\x", "x"); Here(@"away\secret", "s"); Server(There("sub/y", "y"), There("away/secret", "s"));
        var items = await FolderSync.CompareAsync(Local, Remote, L, R, new(SyncDirection.ToServer, true), path =>
        {
            if (path != "sub") return;
            if (!here) Server("rm sub/y", "rmdir sub", "ln -s away sub");
            else { Directory.Delete(Path.Combine(L, "sub"), true); Junction.Create(Path.Combine(L, "sub"), Path.Combine(L, "away")); }
        });
        var item = Assert.Single(items);
        Assert.Equal(("sub", SyncAction.Nothing), (item.Path, item.Action));
        Assert.Contains("link", item.Reason);
    }

    [Fact]
    public async Task Names_that_differ_only_in_case_are_one_file_and_keep_the_name_of_each_side()
    {
        Here(@"Sub\File", "new", 5); Server(There("sub/file", "o"));
        var item = Assert.Single(await Compare(SyncDirection.ToServer));
        await Run([item]);
        Assert.Equal("sub sub/file", TestServer.Shell($"cd {R} && echo $(find . -mindepth 1 | sort | cut -c3-)"));
        Assert.Equal("new", TestServer.Shell($"cat {R}/sub/file"));
    }

    [Fact]
    public async Task Deletes_what_was_chosen_and_still_the_same()
    {
        Here("keep", "k"); Here(@"d\x", "x"); Here("f", "f"); Server("mkdir -p e/sub", There("g", "g"), "touch e/sub/y", There("keep", "k"));
        foreach (var i in await Compare(SyncDirection.ToThisPc, delete: true)) if (i.Action == SyncAction.DeleteHere) await FolderSync.DeleteAsync(i, new(_recorder), Remote, TestContext.Current.CancellationToken);
        Assert.Equal([Path.Combine(L, "d"), Path.Combine(L, "f")], _recorder.Asked);
        foreach (var i in await Compare(SyncDirection.ToServer, delete: true)) if (i.Action == SyncAction.DeleteOnServer) await FolderSync.DeleteAsync(i, Local, Remote, TestContext.Current.CancellationToken);
        Assert.Equal("keep", TestServer.Shell($"ls {R}"));
    }

    [Fact]
    public async Task Nothing_is_deleted_when_something_changed_since_the_comparison()
    {
        Here("sub/changed", "a"); Here("sub/kind", "a"); Here("sub/both", "a"); Here("sub/gone", "a"); Server("mkdir sub");
        var items = await Compare(SyncDirection.ToThisPc, delete: true);
        Assert.Equal(4, items.Count);
        Here("sub/changed", "b", 2); File.Delete(Path.Combine(L, @"sub\kind")); Directory.CreateDirectory(Path.Combine(L, @"sub\kind")); Server("touch sub/both"); File.Delete(Path.Combine(L, @"sub\gone"));
        foreach (var i in items) await Expect.Error(i.Path == "sub/gone" ? ErrorKind.NoSuchFile : ErrorKind.Local, () => FolderSync.DeleteAsync(i, new(_recorder), Remote));

        // The folder around it was replaced by a link to another place with the same file in it.
        Here("sub/last", "l"); Here("elsewhere/last", "l");
        var last = (await Compare(SyncDirection.ToThisPc, delete: true)).Single(i => i.Path == "sub/last");
        Directory.Move(Path.Combine(L, "sub"), Path.Combine(L, "old")); Junction.Create(Path.Combine(L, "sub"), Path.Combine(L, "elsewhere"));
        await Expect.Error(ErrorKind.Local, () => FolderSync.DeleteAsync(last, new(_recorder), Remote));
        Assert.Empty(_recorder.Asked);
        await Assert.ThrowsAsync<ArgumentException>(() => FolderSync.DeleteAsync(last with { Action = SyncAction.Upload }, new(_recorder), Remote));
    }

    [Theory]
    [InlineData(true, "changed")] [InlineData(true, "new")] [InlineData(true, "gone")] [InlineData(true, "hidden")] [InlineData(true, "none")] [InlineData(true, "closed")]
    [InlineData(false, "changed")] [InlineData(false, "new")] [InlineData(false, "gone")] [InlineData(false, "none")]
    public async Task A_folder_is_not_deleted_when_something_in_it_changed(bool there, string what)
    {
        string path = "old/deep/x", other = "old/deep/new";
        Here("keep", "k"); Server(There("keep", "k"));
        if (there) Server(There(path, "1")); else Here(path, "1");
        var item = Assert.Single(await Compare(there ? SyncDirection.ToServer : SyncDirection.ToThisPc, delete: true));
        Assert.Equal("old", item.Path);
        switch (what)
        {
            case "changed": if (there) Server(There(path, "2", 2)); else Here(path, "2", 2); break;
            case "new": if (there) Server(There(other, "2")); else Here(other, "2"); break;
            case "gone": if (there) Server("rm " + path); else File.Delete(Path.Combine(L, path)); break;
            case "hidden": Server("touch \"$(printf 'old/deep/a\\nb')\""); break;   // Not in the list, but it would go too.
            case "closed": Server("chmod 0 old/deep"); break;
        }
        Task Delete() => FolderSync.DeleteAsync(item, there ? Local : new(_recorder), Remote);
        try
        {
            if (what == "none") await Delete();
            else if (what == "closed") await Expect.Error(ErrorKind.PermissionDenied, Delete);
            else Assert.Contains("something in it changed", (await Expect.Error(ErrorKind.Local, Delete)).Message);
        }
        finally { if (what == "closed") Server("chmod 700 old/deep"); }
        if (there) Assert.Equal(what == "none" ? "keep" : "keep old", TestServer.Shell($"echo $(ls {R})"));
        else Assert.Equal(what == "none" ? [Path.Combine(L, "old")] : [], _recorder.Asked);
    }

    [Fact]
    public async Task A_folder_with_something_unreadable_in_it_is_not_offered_for_deletion()
    {
        Here("keep", "k"); Server(There("keep", "k"), There("old/deep/x", "1"), "chmod 0 old/deep");
        try
        {
            var item = Assert.Single(await Compare(SyncDirection.ToServer, delete: true));
            Assert.Equal(("old", SyncAction.Nothing), (item.Path, item.Action));
            Assert.Contains("not offered for deletion", item.Reason);
        }
        finally { Server("chmod 700 old/deep"); }
    }

    [Fact]
    public void Marks_differences_of_two_lists()
    {
        static FileEntry F(string n, long size = 1, int second = 0, FileKind kind = FileKind.File) => new(n, kind, size, new DateTimeOffset(2024, 1, 1, 0, 0, second, TimeSpan.Zero));
        var (here, there) = FolderSync.Differences(
            [F("same"), F("Case"), F("fat", second: 2), F("time", second: 3), F("size", 2), F("mine"), F("dir", 0, 0, FileKind.Directory), F("kind", 0, 0, FileKind.Directory), F("x.macscp-part")],
            [F("same"), F("case"), F("fat"), F("time"), F("size"), F("yours"), F("dir", 0, 50, FileKind.Directory), F("kind"), F("A"), F("a")]);
        Assert.Equal(["kind", "mine", "size", "time"], here.Order());
        Assert.Equal(["A", "a", "kind", "size", "time", "yours"], there.Order(StringComparer.Ordinal));
    }
}
