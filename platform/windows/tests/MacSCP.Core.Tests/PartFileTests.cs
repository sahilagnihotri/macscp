using MacSCP.Core.Files;
using MacSCP.Core.Sftp;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Tests;

/// <summary>What becomes of the part file of a source that changed before its transfer went on.</summary>
public sealed class PartFileTests(TestServer server) : QueueTestBase(server), IClassFixture<TestServer>
{
    private const int Size = 40_000_000;

    /// <summary>Stops a transfer to an empty folder half way.</summary>
    private async Task<(TransferQueue Queue, Guid Id, string Part)> StopHalfWayAsync(TransferRequest request)
    {
        var q = Queue(policy: ConflictPolicy.Overwrite, workers: 1);
        bool stopped = false;
        void Stop(TransferChange _, TransferJob j) { if (!stopped && j.BytesDone > 4_000_000) { stopped = true; ThreadPool.QueueUserWorkItem(_ => q.Cancel(j.Id)); } }
        q.Changed += Stop;
        var id = q.Enqueue(request)[0];
        await Settle(q);
        Assert.Equal(TransferState.Cancelled, q.Find(id)!.State);
        var name = Assert.Single(await NamesAsync(request));
        Assert.True(PartFiles.IsPart(name), name);
        return (q, id, name);
    }

    private async Task<List<string>> NamesAsync(TransferRequest r) => r.Direction == TransferDirection.Upload
        ? [.. (await server.Session.ListAsync(PosixPath.Parent(r.RemotePath))).Select(e => e.Name).Order(StringComparer.Ordinal)]
        : [.. new DirectoryInfo(Path.GetDirectoryName(r.LocalPath)!).EnumerateFileSystemInfos().Select(f => f.Name).Order(StringComparer.Ordinal)];

    private async Task<TransferRequest> PrepareAsync(bool up)
    {
        Directory.CreateDirectory(L("to")); TestServer.Shell($"mkdir {R("to")}");
        File.WriteAllBytes(L("source"), TestServer.Bytes(Size));
        if (!up) await server.Session.UploadAsync(L("source"), R("source"));
        return up ? Up(L("source"), R("to") + "/a.bin") : Down(R("source"), L(@"to\a.bin"));
    }

    private void Change(bool up)
    {
        if (up) File.WriteAllText(L("source"), "short"); else TestServer.Shell($"printf short > {R("source")}");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task The_part_of_an_older_version_goes_when_the_new_one_has_arrived(bool up, bool sameQueue)
    {
        var request = await PrepareAsync(up);
        var (q, id, part) = await StopHalfWayAsync(request);
        await using var first = q;
        if (up) TestServer.Shell($"touch -d 2020-01-01 {R("to")}/{part}");
        Change(up);
        await using var second = Queue(workers: 1);
        if (sameQueue) q.Retry(id); else id = (q = second).Enqueue(request)[0];   // The second one has to look into the folder.
        await Settle(q);
        Assert.Equal((TransferState.Done, null), (q.Find(id)!.State, q.Find(id)!.Reason));
        Assert.Equal(["a.bin"], await NamesAsync(request));
        Assert.Equal("short", up ? TestServer.Shell($"cat {R("to")}/a.bin") : File.ReadAllText(L(@"to\a.bin")));
    }

    [Fact]
    public async Task On_this_PC_only_a_plain_file_that_nobody_uses_goes()
    {
        var request = await PrepareAsync(false);
        var (q, id, part) = await StopHalfWayAsync(request);
        await using var _ = q;
        string stem = part[..^(8 + Part.Length)];
        string Path_(string n) => Path.Combine(L("to"), n);
        string old = stem + "00000000" + Part, linked = stem + "11111111" + Part, folder = stem + "22222222" + Part, junction = stem + "33333333" + Part, busy = stem + "44444444" + Part, open = stem + "55555555" + Part;
        string other = "a.bin.000000000000" + "00000000" + Part, before = "a.bin.000000000000" + Part, longer = "b" + old, plain = "a.bin" + Part, notes = stem + "0000000g" + Part;
        foreach (var n in new[] { old, linked, busy, open, other, before, longer, plain, notes }) File.WriteAllText(Path_(n), n);
        Hard.Link(Path_("twin"), Path_(linked));
        Directory.CreateDirectory(Path_(folder));
        Directory.CreateDirectory(L("elsewhere")); File.WriteAllText(L(@"elsewhere\keep"), "keep");
        Junction.Create(Path_(junction), L("elsewhere"));
        Change(false);
        using (new FileStream(Path_(busy), FileMode.Open, FileAccess.Write, FileShare.None))   // As a transfer in another copy of the app,
        using (new FileStream(Path_(open), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))   // and a program that would let it go.
        {
            await using var fresh = Queue(workers: 1);
            fresh.Enqueue(request);
            await Settle(fresh);
        }
        Assert.Equal(new[] { "a.bin", linked, folder, junction, busy, open, other, before, longer, plain, notes, "twin" }.Order(StringComparer.Ordinal), await NamesAsync(request));
        Assert.Equal("keep", File.ReadAllText(L(@"elsewhere\keep")));
    }

    [Fact]
    public async Task On_the_server_only_a_private_file_of_ours_that_rests_goes()
    {
        var request = await PrepareAsync(true);
        var (q, id, part) = await StopHalfWayAsync(request);
        await using var _ = q;
        string stem = part[..^(8 + Part.Length)];
        string N(char c) => stem + new string(c, 8) + Part;
        string other = "a.bin.000000000000" + "00000000" + Part;
        TestServer.Shell($"cd {R("to")} && for f in {N('0')} {N('1')} {N('2')} {other}; do printf x > $f; chmod 600 $f; touch -d 2020-01-01 $f; done; chmod 644 {N('1')}; touch {N('2')}; mkdir {N('3')}; printf keep > ../{_id}-keep; ln -s ../{_id}-keep {N('4')}; touch -h -d 2020-01-01 {N('4')}");
        TestServer.Shell($"cd {R("to")} && printf x > {N('5')} && chmod 600 {N('5')} && touch -d 2020-01-01 {N('5')}", "root");
        TestServer.Shell($"rm {R("to")}/{part}");
        Change(true);
        await using var fresh = Queue(workers: 1);
        fresh.Enqueue(request);
        await Settle(fresh);
        Assert.Equal(new[] { "a.bin", N('1'), N('2'), N('3'), N('4'), N('5'), other }.Order(StringComparer.Ordinal), await NamesAsync(request));
        Assert.Equal("keep", TestServer.Shell($"cat {R("keep")}"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_part_with_a_name_from_before_is_named_once_and_stays(bool up)
    {
        Directory.CreateDirectory(L("to")); TestServer.Shell($"mkdir {R("to")}");
        File.WriteAllText(L("source"), "new"); TestServer.Shell($"printf new > {R("source")}");
        TransferRequest To(string name) => up ? Up(L("source"), R("to") + "/" + name) : Down(R("source"), Path.Combine(L("to"), name));
        void Put(string name) { if (up) TestServer.Shell($"printf old > {R("to")}/{name}"); else File.WriteAllText(Path.Combine(L("to"), name), "old"); }
        string longName = new('n', 250), id = ".0123456789ab", plain = "a.bin" + Part, withId = "a.bin" + id + Part, gone = "a.bin.222222222222" + Part, folder = "a.bin.333333333333" + Part;
        string cut = longName[..(255 - id.Length - Part.Length)] + id + Part;
        string[] others = ["b.bin" + Part, "b.bin" + id + Part, "xa.bin" + id + Part, "a.bin.FFFFFFFFFFFF" + Part, "a.bin.more" + id + Part, "a.bin.notes" + Part];
        foreach (var n in new[] { plain, withId, gone, cut }.Concat(others)) Put(n);
        if (up) TestServer.Shell($"mkdir {R("to")}/{folder}"); else Directory.CreateDirectory(Path.Combine(L("to"), folder));

        await using var q = Queue(policy: ConflictPolicy.Overwrite, workers: 1);
        async Task<string?> SendAsync(string name)
        {
            var id = q.Enqueue(To(name))[0];
            await Settle(q);
            Assert.Equal(TransferState.Done, q.Find(id)!.State);
            return q.Find(id)!.Reason;
        }
        Assert.Null(await SendAsync("c.bin"));   // Reads the folder. None of them is beside this one.
        if (up) TestServer.Shell($"rm {R("to")}/{gone}"); else File.Delete(Path.Combine(L("to"), gone));
        var told = await SendAsync("a.bin");
        Assert.EndsWith($"left there: {withId}, {plain}", told);
        Assert.Null(await SendAsync("a.bin"));
        Assert.EndsWith($"left there: {cut}", await SendAsync(longName));

        Assert.Equal(new[] { "a.bin", "c.bin", longName, plain, withId, cut, folder }.Concat(others).Order(StringComparer.Ordinal), await NamesAsync(To("a.bin")));
        foreach (var n in new[] { plain, withId, cut }.Concat(others))
            Assert.Equal("old", up ? TestServer.Shell($"cat {R("to")}/{n}") : File.ReadAllText(Path.Combine(L("to"), n)));
    }

    [Fact]
    public async Task Of_many_parts_from_before_three_are_named()
    {
        Directory.CreateDirectory(L("to"));
        TestServer.Shell($"printf new > {R("source")}");
        foreach (char c in "12345") File.WriteAllText(L(@"to\a.bin." + new string(c, 12) + Part), "old");
        await using var q = Queue(workers: 1);
        var id = q.Enqueue(Down(R("source"), L(@"to\a.bin")))[0];
        await Settle(q);
        string N(char c) => "a.bin." + new string(c, 12) + Part;
        Assert.EndsWith($"left there: {N('1')}, {N('2')}, {N('3')} and 2 more", q.Find(id)!.Reason);
        Assert.Equal(6, Directory.GetFiles(L("to")).Length);
    }

    [Theory]
    [InlineData("a.0123456789ab01234567.macscp-part", true)]
    [InlineData("0123456789ab01234567.macscp-part", false)]
    [InlineData("a.0123456789ab.macscp-part", false)]
    [InlineData("a.0123456789AB01234567.macscp-part", false)]
    [InlineData("a0123456789ab012345678.macscp-part", false)]
    [InlineData("a.0123456789ab01234567.macscp-part2", false)]
    public void Knows_its_names(string name, bool ours) => Assert.Equal(ours, PartFiles.IsPart(name));
}

internal static partial class Hard
{
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string link, string file, nint security);
    public static void Link(string link, string file) => Assert.True(CreateHardLink(link, file, 0));
}
