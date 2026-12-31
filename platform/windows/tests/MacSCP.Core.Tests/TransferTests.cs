using System.Runtime.InteropServices;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Tests;

public sealed partial class TransferTests(TestServer server) : IClassFixture<TestServer>
{
    private const int Step = SftpSession.ChunkSize, WindowBytes = SftpSession.Window * SftpSession.ChunkSize;
    private const string Part = SftpSession.PartSuffix;
    private string R(string name = "r") => $"{server.Remote}/{name}-{Guid.NewGuid():N}";
    private string L(string name = "l") => Path.Combine(server.Local, $"{name}-{Guid.NewGuid():N}");

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CreateHardLink(string link, string target, nint security);

    private async Task PutAsync(string remote, byte[] data)
    {
        var f = L("put"); File.WriteAllBytes(f, data);
        await server.Session.UploadAsync(f, remote, overwrite: true);
    }

    [Fact]
    public async Task Upload_reads_only_the_file_that_is_really_in_the_given_folder()
    {
        string real = L("real"), other = L("other"), link = L("link"), remote = R();
        foreach (var d in new[] { real, other }) { Directory.CreateDirectory(d); File.WriteAllText(Path.Combine(d, "f"), d); }
        Junction.Create(link, other);
        var folder = NativeFile.RealFolder(real);
        foreach (var wrong in new[] { link, other })
        {
            var e = await Assert.ThrowsAsync<MacScpException>(() => server.Session.UploadAsync(Path.Combine(wrong, "f"), remote, folder: folder));
            Assert.Contains("was replaced", e.Message);
        }
        Assert.Equal("", TestServer.Shell($"ls {remote}* 2>/dev/null || true"));
        await server.Session.UploadAsync(Path.Combine(real, "F"), remote, folder: folder);   // Windows does not mind the case.
        Assert.Equal(real, TestServer.Shell($"cat {remote}"));
    }

    [Fact]
    public async Task An_upload_stays_private_when_its_folder_is_swapped_meanwhile()
    {
        string r = R(), local = L("late");
        File.WriteAllBytes(local, TestServer.Bytes(3_000_000));
        TestServer.Shell($"mkdir -p {r}/real {r}/other && echo mine > {r}/other/f && echo old > {r}/real/f && chmod 644 {r}/real/f");
        bool swapped = false;
        var e = await Assert.ThrowsAsync<MacScpException>(() => server.Session.UploadAsync(local, $"{r}/real/f", overwrite: true, targetFolder: $"{r}/real", progress: (done, _) =>
        {
            if (done == 0 || swapped) return;
            swapped = true;
            TestServer.Shell($"cd {r} && mv real moved && ln -s other real");
        }));
        Assert.Contains("was replaced", e.Message);
        Assert.Equal("mine|old|f 644|f.* 600", TestServer.Shell($"cd {r} && echo \"$(cat other/f)|$(cat moved/f)|$(stat -c '%n %a' moved/f | sed 's|.*/||')|$(stat -c '%n %a' moved/f.* | sed 's|.*/f[^ ]*|f.*|')\""));
    }

    [Fact]
    public async Task Upload_replaces_nothing_when_its_folder_became_a_link_meanwhile()
    {
        string r = R(), local = L("new");
        File.WriteAllText(local, "new");
        TestServer.Shell($"mkdir -p {r}/real {r}/other && echo mine > {r}/other/f && ln -s other {r}/link");
        // The path was {r}/link when the user looked, and a real folder then.
        var e = await Assert.ThrowsAsync<MacScpException>(() => server.Session.UploadAsync(local, $"{r}/link/f", overwrite: true, targetFolder: $"{r}/link"));
        Assert.Contains("was replaced", e.Message);
        Assert.Equal("mine", TestServer.Shell($"cat {r}/other/f"));
        Assert.Equal("0", TestServer.Shell($"cat {r}/other/f.* | wc -c"));   // Not a byte went there.
        await server.Session.UploadAsync(local, $"{r}/link/f", overwrite: true, targetFolder: $"{r}/other");   // A link the user knew of is fine.
        Assert.Equal("new", TestServer.Shell($"cat {r}/other/f"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(Step)]
    [InlineData(WindowBytes + 7)]
    [InlineData(5_000_001)]
    public async Task Round_trip_keeps_bytes_and_time(int size)
    {
        var data = TestServer.Bytes(size);
        string source = L(), remote = R(), back = L();
        File.WriteAllBytes(source, data);
        File.SetLastWriteTimeUtc(source, new DateTime(2023, 4, 5, 6, 7, 8, DateTimeKind.Utc));
        var up = new List<long>(); var down = new List<long>();
        await server.Session.UploadAsync(source, remote, progress: (d, t) => { Assert.Equal(size, t); up.Add(d); });
        await server.Session.DownloadAsync(remote, back, progress: (d, _) => down.Add(d));
        Assert.Equal(data, File.ReadAllBytes(back));
        Assert.Equal(new DateTime(2023, 4, 5, 6, 7, 8, DateTimeKind.Utc), File.GetLastWriteTimeUtc(back));
        Assert.Equal("644", TestServer.Shell($"stat -c %a {remote}"));
        Assert.All([up, down], p => { Assert.Equal(p.Order(), p); Assert.Equal(size, p[^1]); });
        Assert.Null(await server.Session.FindAsync(remote + Part));
        Assert.False(File.Exists(back + Part));
    }

    [Fact]
    public async Task Replacing_a_file_keeps_its_mode()
    {
        var remote = R();
        TestServer.Shell($"echo old > {remote}; chmod 750 {remote}");
        await PutAsync(remote, [1, 2, 3]);
        Assert.Equal("750 3", TestServer.Shell($"stat -c '%a %s' {remote}"));
    }

    [Theory]
    [InlineData("tester", "team", true, null)]
    [InlineData("guest", "team", false, "owner")]    // Only root gives files away.
    [InlineData("guest", "nobody", false, "owner, group, rights", "664", "644")]   // Our group must not get what theirs had.
    [InlineData("tester", "nobody", true, "group and rights", "640", "600")]
    [InlineData("tester", "nobody", true, "group", "644", "644")]
    [InlineData("guest", "nobody", true, null, "664", "664", true)]
    public async Task Replacing_a_file_keeps_its_owner_and_group_or_says_so(string owner, string group, bool kept, string? told, string was = "664", string mode = "664", bool asRoot = false)
    {
        var remote = R();
        TestServer.Shell($"echo old > {remote}; chown {owner}:{group} {remote}; chmod {was} {remote}", "root");
        var local = server.LocalFile(Path.GetRandomFileName(), [1, 2, 3]);
        await using var session = asRoot ? await server.ConnectAsRootAsync() : await server.ConnectAsync();
        var remark = await session.UploadAsync(local, remote, overwrite: true);
        Assert.Equal(told is null ? null : $"the server did not take over its {told}", remark);
        var now = TestServer.Shell($"stat -c '%U %G %a %s' {remote}").Split(' ');
        Assert.Equal((kept ? owner : "tester", told?.Contains("group") == true ? "tester" : group, mode, "3"), (now[0], now[1], now[2], now[3]));
    }

    [Fact]
    public async Task Replacing_a_link_keeps_the_mode_of_the_file_it_pointed_at_or_stays_private()
    {
        string link = R(), dangling = R(), target = R("target");
        TestServer.Shell($"echo secret > {target}; chmod 640 {target}; ln -s {target} {link}; ln -s /nowhere {dangling}");
        await PutAsync(link, [1]);
        await PutAsync(dangling, [1]);
        Assert.Equal(["640", "600"], TestServer.Shell($"stat -c %a {link} {dangling}").Split('\n'));
        Assert.Equal("secret", TestServer.Shell($"cat {target}"));
    }

    [Fact]
    public async Task A_part_file_that_others_can_write_is_not_continued()
    {
        var data = TestServer.Bytes(2_000_000); string remote = R(), source = L(), back = L();
        File.WriteAllBytes(source, data);
        TestServer.Shell($"head -c 1500000 /dev/zero > {remote}{Part}; chmod 606 {remote}{Part}");
        long? first = null;
        await server.Session.UploadAsync(source, remote, resume: true, progress: (d, _) => first ??= d);
        Assert.Equal(0, first);
        await server.Session.DownloadAsync(remote, back);
        Assert.Equal(data, File.ReadAllBytes(back));
    }

    [Fact]
    public async Task A_backslash_or_dots_in_the_path_cannot_steer_a_download_elsewhere()
    {
        var remote = R("w") + "\\y"; TestServer.Shell($"touch '{remote}'");
        var folder = L(); Directory.CreateDirectory(folder);
        await Expect.Error(ErrorKind.Local, () => server.Session.DownloadAsync(remote, server.Local + "\\" + PosixPath.LastComponent(remote)));
        await Expect.Error(ErrorKind.Local, () => server.Session.DownloadAsync(remote, folder + @"\..\z"));
        Assert.False(File.Exists(Path.Combine(server.Local, "z")));
    }

    [Fact]
    public async Task Cancel_keeps_the_part_private_and_the_old_file_untouched_then_resume_completes()
    {
        var data = TestServer.Bytes(6_000_000);
        string source = L(), remote = R();
        File.WriteAllBytes(source, data);
        TestServer.Shell($"echo old > {remote}");
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.Session.UploadAsync(source, remote, overwrite: true, progress: (d, _) => { if (d > 3_000_000) cancel.Cancel(); }, ct: cancel.Token));
        Assert.Equal("old", TestServer.Shell($"cat {remote}"));
        Assert.Equal("600", TestServer.Shell($"stat -c %a {remote}{Part}"));
        long partSize = (await server.Session.LstatAsync(remote + Part)).Size;
        long? first = null;
        await server.Session.UploadAsync(source, remote, resume: true, overwrite: true, progress: (d, _) => first ??= d);
        Assert.Equal(partSize - WindowBytes, first);
        var back = L(); await server.Session.DownloadAsync(remote, back);
        Assert.Equal(data, File.ReadAllBytes(back));
    }

    // Holes in the last window are what an out of order server leaves behind.
    [Fact]
    public async Task Upload_resume_repairs_holes_in_the_last_window()
    {
        var data = TestServer.Bytes(3_000_000);
        string source = L(), remote = R();
        File.WriteAllBytes(source, data);
        await PutAsync(remote + Part, data[..2_000_000]);
        TestServer.Shell($"chmod 600 {remote}{Part}; dd if=/dev/zero of={remote}{Part} bs=1 seek={2_000_000 - WindowBytes + 10} count=5000 conv=notrunc 2>/dev/null");
        await server.Session.UploadAsync(source, remote, resume: true);
        var back = L(); await server.Session.DownloadAsync(remote, back);
        Assert.Equal(data, File.ReadAllBytes(back));
    }

    [Fact]
    public async Task Download_cancel_then_resume()
    {
        var data = TestServer.Bytes(6_000_000);
        string remote = R(), local = L();
        await PutAsync(remote, data);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.Session.DownloadAsync(remote, local, progress: (d, _) => { if (d > 3_000_000) cancel.Cancel(); }, ct: cancel.Token));
        Assert.False(File.Exists(local));
        long part = new FileInfo(local + Part).Length;
        Assert.InRange(part, 3_000_000, 5_999_999);
        long? first = null;
        await server.Session.DownloadAsync(remote, local, resume: true, progress: (d, _) => first ??= d);
        Assert.Equal(part, first);
        Assert.Equal(data, File.ReadAllBytes(local));
    }

    [Fact]
    public async Task A_part_that_is_too_long_or_not_asked_for_is_restarted()
    {
        var data = TestServer.Bytes(1000);
        string remote = R(), local = L();
        await PutAsync(remote, data);
        File.WriteAllBytes(local + Part, new byte[2000]);
        await server.Session.DownloadAsync(remote, local, resume: true);
        Assert.Equal(data, File.ReadAllBytes(local));
        File.WriteAllBytes(local + Part, new byte[500]);
        await server.Session.DownloadAsync(remote, local, overwrite: true);
        Assert.Equal(data, File.ReadAllBytes(local));

        TestServer.Shell($"head -c 2000 /dev/zero > {remote}{Part}");
        File.WriteAllBytes(local, data);
        await server.Session.UploadAsync(local, remote, resume: true, overwrite: true);
        Assert.Equal("1000", TestServer.Shell($"stat -c %s {remote}"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_planted_hard_link_at_the_part_path_is_not_written_through(bool resume)
    {
        var data = TestServer.Bytes(1000);
        string remote = R(), local = L(), victim = L("victim");
        await PutAsync(remote, data);
        File.WriteAllText(victim, "precious");
        Assert.True(CreateHardLink(local + Part, victim, 0));
        await server.Session.DownloadAsync(remote, local, resume);
        Assert.Equal("precious", File.ReadAllText(victim));
        Assert.Equal(data, File.ReadAllBytes(local));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_planted_junction_at_the_part_path_is_removed_not_followed(bool resume)
    {
        string remote = R(), local = L(), victim = L("victim");
        await PutAsync(remote, [1]);
        Directory.CreateDirectory(victim); File.WriteAllText(Path.Combine(victim, "keep"), "x");
        Junction.Create(local + Part, victim);
        await server.Session.DownloadAsync(remote, local, resume);
        Assert.True(File.Exists(Path.Combine(victim, "keep")));
        Assert.Equal([1], File.ReadAllBytes(local));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_planted_link_at_the_remote_part_path_is_not_written_through(bool resume)
    {
        string remote = R(), victim = R("victim"), local = L();
        File.WriteAllBytes(local, TestServer.Bytes(2_000_000));
        TestServer.Shell($"head -c 1000000 /dev/zero > {victim}; ln -s {victim} {remote}{Part}");
        await server.Session.UploadAsync(local, remote, resume);
        Assert.Equal("1000000", TestServer.Shell($"stat -c %s {victim}"));
        Assert.Equal("regular file", TestServer.Shell($"stat -c %F {remote}"));
    }

    [Theory]
    [InlineData("a:b")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("x.")]
    public async Task Names_windows_cannot_hold_are_refused(string name)
    {
        var remote = R(); await PutAsync(remote, [1]);
        await Expect.Error(ErrorKind.Local, () => server.Session.DownloadAsync(remote, Path.Combine(server.Local, name)));
        Assert.False(File.Exists(Path.Combine(server.Local, "a")));
    }

    [Fact]
    public async Task Wrong_kinds_and_missing_files()
    {
        string dir = R(), localDir = L(), file = R();
        await server.Session.MakeDirectoryAsync(dir); Directory.CreateDirectory(localDir); await PutAsync(file, [1]);
        await Expect.Error(ErrorKind.Local, () => server.Session.DownloadAsync(dir, L()));
        await Expect.Error(ErrorKind.NoSuchFile, () => server.Session.DownloadAsync(R(), L()));
        await Expect.Error(ErrorKind.AlreadyExists, () => server.Session.DownloadAsync(file, localDir));
        await Expect.Error(ErrorKind.NoSuchFile, () => server.Session.UploadAsync(L(), R()));
        await Expect.Error(ErrorKind.AlreadyExists, () => server.Session.UploadAsync(server.LocalFile("one", [1]), dir));
        await Expect.Error(ErrorKind.PermissionDenied, () => server.Session.UploadAsync(server.LocalFile("one", [1]), "/etc/nope"));
        await Expect.Error(ErrorKind.Local, () => server.Session.DownloadAsync(file, "relative"));
    }

    [Fact]
    public async Task Paths_longer_than_260_characters_download_and_resume()
    {
        var data = TestServer.Bytes(1000); var remote = R(); await PutAsync(remote, data);
        var deep = Path.Combine(server.Local, new string('a', 120), new string('b', 120)); Directory.CreateDirectory(deep);
        var local = Path.Combine(deep, "file");
        File.WriteAllBytes(local + Part, data[..400]);
        long? first = null;
        await server.Session.DownloadAsync(remote, local, resume: true, progress: (d, _) => first ??= d);
        Assert.Equal(400, first);
        Assert.Equal(data, File.ReadAllBytes(local));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_lost_or_frozen_connection_is_reported_and_keeps_the_part(bool upload, bool freeze)
    {
        using var proxy = new CuttableProxy();
        await using var s = new SftpSession(server.Settings() with { Port = proxy.Port, OperationTimeout = TimeSpan.FromSeconds(1) });
        await s.ConnectAsync();
        string remote = R(), local = L(); var data = TestServer.Bytes(20_000_000);
        var clock = new System.Diagnostics.Stopwatch();   // From the break on. How long the preparation takes says nothing.
        void Break(long done, long _) { if (done > 1_000_000) { clock.Start(); if (freeze) proxy.Freeze(); else proxy.Cut(); } }
        if (upload)
        {
            File.WriteAllBytes(local, data);
            await Expect.Error(ErrorKind.Ssh, () => s.UploadAsync(local, remote, progress: Break));
            Assert.NotNull(await server.Session.FindAsync(remote + Part));
            Assert.Null(await server.Session.FindAsync(remote));
        }
        else
        {
            await PutAsync(remote, data);
            await Expect.Error(ErrorKind.Ssh, () => s.DownloadAsync(remote, local, progress: Break));
            Assert.True(File.Exists(local + Part));
            Assert.False(File.Exists(local));
        }
        await Expect.Error(ErrorKind.Ssh, () => s.ListAsync("/"));
        // The time limit of one request, not the keepalive of the library, which needs 40 seconds.
        Assert.InRange(clock.Elapsed, TimeSpan.FromTicks(1), TimeSpan.FromSeconds(20));
    }

    /// <summary>A socket file is a reparse point that anyone may create, unlike a symbolic link.</summary>
    [Fact]
    public void A_part_that_is_a_reparse_point_is_not_opened()
    {
        var path = Path.Combine(server.Local, Guid.NewGuid().ToString("N")[..6]);
        File.WriteAllText(path, "x");
        using (var plain = NativeFile.OpenPart(path)) Assert.NotNull(plain);
        File.Delete(path);
        using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        Assert.True(new FileInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.Null(NativeFile.OpenPart(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_that_is_there_or_appears_meanwhile_is_left_alone(bool before)
    {
        string remote = R(), local = L(), source = server.LocalFile("src-" + Guid.NewGuid().ToString("N"), TestServer.Bytes(100_000));
        await PutAsync(remote, [1]);
        if (before) File.WriteAllText(local, "theirs");
        await Expect.Error(ErrorKind.AlreadyExists, () => server.Session.DownloadAsync(remote, local, progress: (_, _) => { Assert.False(before, "bytes were sent for nothing"); File.WriteAllText(local, "theirs"); }));
        Assert.Equal("theirs", File.ReadAllText(local));

        var target = R();
        if (before) TestServer.Shell($"printf theirs > {target}");
        await Expect.Error(ErrorKind.AlreadyExists, () => server.Session.UploadAsync(source, target, progress: (d, _) => { Assert.False(before, "bytes were sent for nothing"); if (d == 0) TestServer.Shell($"printf theirs > {target}"); }));
        Assert.Equal("theirs", TestServer.Shell($"cat {target}"));
    }

    // Every step of the end of an upload takes a while here, so the cancels hit before, between and after them. The last one is never cancelled.
    [Fact]
    public async Task Cancelling_an_upload_never_leaves_the_server_without_the_file()
    {
        using var proxy = new CuttableProxy(delay: 250);
        async Task<(string State, string Content)> Try(SftpSession s, int after)
        {
            string remote = R("cancel"), source = L("cancel");
            await File.WriteAllTextAsync(source, "new"); TestServer.Shell($"printf old > {remote}");
            using var cancel = new CancellationTokenSource();
            try { await s.UploadAsync(source, remote, overwrite: true, progress: (d, _) => { if (d == 3) cancel.CancelAfter(after); }, ct: cancel.Token); }
            catch (OperationCanceledException) { return ("cancelled", TestServer.Shell($"cat {remote} 2>/dev/null || echo gone")); }
            return ("done", TestServer.Shell($"cat {remote} 2>/dev/null || echo gone"));
        }
        var sessions = new List<SftpSession>();
        try
        {
            for (int i = 0; i < 12; i++) { var s = new SftpSession(server.Settings() with { Port = proxy.Port }); sessions.Add(s); await s.ConnectAsync(); }
            var results = await Task.WhenAll(sessions.Select((s, i) => Try(s, i == 11 ? 300_000 : 1 + i * 180)));
            Assert.All(results, r => Assert.Equal(r.State == "done" ? "new" : "old", r.Content));
            Assert.Contains(results, r => r.State == "cancelled");
            Assert.Contains(results, r => r.State == "done");
        }
        finally { foreach (var s in sessions) await s.DisposeAsync(); }
    }

    [Fact]
    public async Task An_upload_survives_a_server_that_refuses_times_and_rights()
    {
        await using var s = new SftpSession(server.Settings() with { Username = "limited" });
        await s.ConnectAsync();
        string source = L(), remote = "/home/limited/" + Guid.NewGuid().ToString("N");
        File.WriteAllText(source, "x");
        try
        {
            Assert.Equal("the server did not take over its rights and date", await s.UploadAsync(source, remote));
            Assert.Equal([Path.GetFileName(remote)], (await s.ListAsync("/home/limited")).Select(e => e.Name).Where(n => n.StartsWith(Path.GetFileName(remote))));
        }
        finally { await s.RemoveFileAsync(remote); }
    }

    [Theory]
    [InlineData(1969, false)] [InlineData(1970, true)] [InlineData(2050, true)] [InlineData(2110, false)]
    public async Task A_date_sftp_cannot_hold_is_left_out(int year, bool fits)
    {
        string source = L(), remote = R();
        File.WriteAllText(source, "x"); File.SetLastWriteTimeUtc(source, new(year, 5, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(fits ? null : "the server did not take over its date", await server.Session.UploadAsync(source, remote));
        Assert.Equal(fits ? year : DateTime.UtcNow.Year, (await server.Session.LstatAsync(remote)).Modified.UtcDateTime.Year);
    }

    [Theory]
    [InlineData("read only")] [InlineData("open")] [InlineData("hidden")]
    public async Task A_target_that_cannot_be_replaced_is_noticed_before_the_download(string state)
    {
        string remote = R(), local = L();
        await PutAsync(remote, [1, 2, 3]);
        File.WriteAllText(local, "old");
        if (state == "hidden") File.SetAttributes(local, FileAttributes.Hidden);
        if (state == "read only") File.SetAttributes(local, FileAttributes.ReadOnly);
        bool began = false;
        Task Get() => server.Session.DownloadAsync(remote, local, overwrite: true, progress: (_, _) => began = true);
        if (state == "hidden")
        {
            await Get();
            Assert.Equal([1, 2, 3], File.ReadAllBytes(local));
            Assert.True(File.GetAttributes(local).HasFlag(FileAttributes.Hidden));
            return;
        }
        using (state == "open" ? File.Open(local, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
            Assert.Contains(local, (await Expect.Error(ErrorKind.Local, Get)).Message);
        Assert.False(began);
        File.SetAttributes(local, FileAttributes.Normal);
        Assert.Equal("old", File.ReadAllText(local));
    }

    [Fact]
    public async Task The_longest_names_go_both_ways()
    {
        foreach (var name in new[] { new string('a', 255), new string('\u6F22', 83) + ".txt" })
        {
            string source = L(), remote = server.Remote + "/" + name, local = Path.Combine(server.Local, name);
            File.WriteAllText(source, name);
            await server.Session.UploadAsync(source, remote, partId: "0123456789abcdef");
            await server.Session.DownloadAsync(remote, local, partId: "0123456789abcdef");
            Assert.Equal(name, File.ReadAllText(local));
        }
    }
}
