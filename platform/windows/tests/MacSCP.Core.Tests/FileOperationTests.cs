using MacSCP.Core.Files;

namespace MacSCP.Core.Tests;

public sealed class FileOperationTests(TestServer server) : IClassFixture<TestServer>
{
    private string New(string name = "x") => $"{server.Remote}/{name}-{Guid.NewGuid():N}";

    [Fact]
    public async Task List_shows_kinds_sizes_modes_and_does_not_follow_links()
    {
        var d = New();
        TestServer.Shell($"mkdir -p {d}/folder && cd {d} && printf hello > file && chmod 640 file && touch -d '2024-05-06 07:08:09' file && ln -s file link && ln -s /nowhere dangling && ln -s folder dirlink && mkfifo pipe && touch .hidden 'å ü.txt'");
        var all = (await server.Session.ListAsync(d)).ToDictionary(e => e.Name);
        Assert.Equal([".hidden", "dangling", "dirlink", "file", "folder", "link", "pipe", "å ü.txt"], all.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(new FileEntry("file", FileKind.File, 5, new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero), Convert.ToInt32("640", 8)), all["file"]);
        Assert.Equal(FileKind.Directory, all["folder"].Kind);
        Assert.Equal(FileKind.Other, all["pipe"].Kind);
        Assert.All(["link", "dangling", "dirlink"], n => Assert.Equal(FileKind.Symlink, all[n].Kind));
    }

    [Fact]
    public async Task Long_listing_is_complete()
    {
        var d = New();
        TestServer.Shell($"mkdir {d} && cd {d} && seq 1 2500 | xargs touch");
        Assert.Equal(2500, (await server.Session.ListAsync(d)).Select(e => e.Name).Distinct().Count());
    }

    [Fact]
    public async Task Errors_are_precise()
    {
        var s = server.Session; var missing = New();
        await Expect.Error(ErrorKind.NoSuchFile, () => s.ListAsync(missing));
        await Expect.Error(ErrorKind.NoSuchFile, () => s.LstatAsync(missing));
        await Expect.Error(ErrorKind.NoSuchFile, () => s.RemoveFileAsync(missing));
        await Expect.Error(ErrorKind.NoSuchFile, () => s.RemoveDirectoryAsync(missing));
        await Expect.Error(ErrorKind.NoSuchFile, () => s.RenameAsync(missing, New()));
        await Expect.Error(ErrorKind.PermissionDenied, () => s.ListAsync("/root"));
        await Expect.Error(ErrorKind.PermissionDenied, () => s.MakeDirectoryAsync("/etc/x"));
        await Expect.Error(ErrorKind.Local, () => s.LstatAsync("/etc\0/x"));
        Assert.Null(await s.FindAsync(missing));
    }

    [Fact]
    public async Task Create_rename_chmod_and_taken_names()
    {
        var s = server.Session; string dir = New(), file = New(), other = New();
        await s.MakeDirectoryAsync(dir);
        await s.TouchAsync(file);
        await s.TouchAsync(other);
        // Alpine sets the setgid bit on home folders and new folders inherit it, so look at the last three digits.
        Assert.Equal(["755", "644"], TestServer.Shell($"stat -c %a {dir} {file}").Split('\n').Select(m => m[^3..]));
        await Expect.Error(ErrorKind.AlreadyExists, () => s.MakeDirectoryAsync(dir));
        await Expect.Error(ErrorKind.AlreadyExists, () => s.TouchAsync(file));
        await Expect.Error(ErrorKind.AlreadyExists, () => s.RenameAsync(file, other));
        await s.ChmodAsync(file, Convert.ToInt32("4711", 8));
        Assert.Equal("4711", TestServer.Shell($"stat -c %a {file}"));
        var renamed = New("ny namn").Replace(' ', '_');
        await s.RenameAsync(file, renamed);
        Assert.Null(await s.FindAsync(file));
        Assert.Equal(FileKind.File, (await s.LstatAsync(renamed)).Kind);
    }

    [Fact]
    public async Task Links()
    {
        var s = server.Session; string target = New(), link = New();
        TestServer.Shell($"printf abc > {target}");
        await s.CreateSymlinkAsync(target, link);
        Assert.Equal(target, await s.ReadLinkAsync(link));
        Assert.Equal(FileKind.File, (await s.StatAsync(link)).Kind);
        Assert.Equal(FileKind.Symlink, (await s.LstatAsync(link)).Kind);
        await s.RemoveFileAsync(link);
        Assert.Equal("abc", TestServer.Shell($"cat {target}"));
    }

    [Fact]
    public async Task Recursive_delete_removes_the_tree_and_never_what_links_point_at()
    {
        string tree = New("tree"), outside = New("outside");
        TestServer.Shell($"mkdir -p {tree}/a/b {outside} && touch {tree}/f {tree}/a/b/g {outside}/keep && ln -s {outside} {tree}/a/out && ln -s {outside}/keep {tree}/k");
        await server.Session.RemoveRecursiveAsync(tree);
        Assert.Null(await server.Session.FindAsync(tree));
        Assert.NotNull(await server.Session.FindAsync(outside + "/keep"));

        // The start itself is a link to a folder.
        var link = New(); TestServer.Shell($"ln -s {outside} {link}");
        await server.Session.RemoveRecursiveAsync(link);
        Assert.Null(await server.Session.FindAsync(link));
        Assert.NotNull(await server.Session.FindAsync(outside + "/keep"));
    }

    // "a\377" and "a" with the sign for an unreadable letter look the same in the list, and only the second can be named.
    [Fact]
    public async Task A_name_that_is_not_utf8_never_leads_to_another_file()
    {
        var s = server.Session; var d = New();
        TestServer.Shell($"mkdir {d} && cd {d} && bad=$(printf 'a\\377') && printf 123 > \"$bad\" && printf other > \"$(printf 'a\\357\\277\\275')\" && mkdir \"$(printf 'd\\377')\" && ln -s \"$bad\" link && ln -s \"$(printf 'd\\377')\" folder && touch good");
        var before = TestServer.Shell($"ls -lA {d} | od -c");
        Assert.Equal([5, 3], (await s.ListAsync(d)).Where(e => e.Name == "a\uFFFD").Select(e => e.Size).OrderDescending());   // Both are shown.
        var bad = d + "/a\uFFFD";
        Func<Task>[] all =
        [
            () => s.FindAsync(bad), () => s.StatAsync(bad), () => s.RemoveFileAsync(bad), () => s.RenameAsync(bad, d + "/b"), () => s.RenameAsync(d + "/good", d + "/new\uFFFD"), () => s.ChmodAsync(bad, 0x1FF),
            () => s.ReadAsync(bad, 0, _ => { }, _ => default), () => s.DownloadAsync(bad, Path.Combine(server.Local, "never")), () => s.UploadAsync(server.LocalFile("up", [1]), bad),
            () => s.ListAsync(d + "/d\uFFFD"), () => s.RemoveRecursiveAsync(d + "/d\uFFFD"), () => s.CreateSymlinkAsync("a\uFFFD", d + "/new"),
            () => s.ReadLinkAsync(d + "/link"), () => s.RealPathAsync(d + "/folder"), () => s.MakeDirectoryAsync(d + "/half\uD83D"),
        ];
        foreach (var (action, n) in all.Select((a, n) => (a, n)))
        {
            var e = await Assert.ThrowsAsync<MacScpException>(action);
            Assert.True(e.Kind == ErrorKind.Local && e.Message.Contains("not UTF-8"), $"{n}: {e.Message}");
        }
        Assert.Contains("was not deleted, because the name", (await Expect.Error(ErrorKind.Local, () => s.RemoveRecursiveAsync(d))).Message);
        Assert.Equal(before, TestServer.Shell($"ls -lA {d} | od -c"));   // Nothing changed, also not the other files of the folder.
        Assert.False(File.Exists(Path.Combine(server.Local, "never")));
        await s.RenameAsync(d + "/good", d + "/\U0001F600 \u00E5");   // Every real letter still works.
        Assert.Equal(ErrorKind.Local, Sftp.SftpSession.Map(new InvalidDataException(), d)!.Kind);
    }
}
