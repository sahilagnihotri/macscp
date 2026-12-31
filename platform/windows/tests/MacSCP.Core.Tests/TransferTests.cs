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
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Break(long done, long _) { if (done > 1_000_000) { if (freeze) proxy.Freeze(); else proxy.Cut(); } }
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
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(20));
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
}

internal static class Junction
{
    /// <summary>Links to folders need no special rights as a junction, unlike symbolic links.</summary>
    public static void Create(string link, string target)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { RedirectStandardOutput = true })!;
        p.StandardOutput.ReadToEnd(); p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }
}
