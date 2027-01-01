using MacSCP.Core.Files;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Tests;

/// <summary>Records instead of deleting. Every test that feeds a dangerous path uses this.</summary>
public sealed class RecordingRemover : ILocalRemover
{
    public List<string> Asked { get; } = [];
    public void RemoveFile(string path) => Asked.Add(path);
    public void RemoveTree(string path) => Asked.Add(path);
}

public sealed class LocalSourceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("macscp-ls-").FullName;
    private readonly RecordingRemover _recorder = new();
    private LocalSource Recorded => new(_recorder);
    private LocalSource Real => new(new PermanentRemover());
    private string P(params string[] parts) => Path.Combine([_dir, .. parts]);
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public async Task Lists_files_folders_links_and_hidden_items()
    {
        File.WriteAllText(P("file"), "hello"); File.SetLastWriteTimeUtc(P("file"), new(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        Directory.CreateDirectory(P("folder")); Junction.Create(P("junction"), P("folder"));
        File.WriteAllText(P("hidden"), ""); File.SetAttributes(P("hidden"), FileAttributes.Hidden | FileAttributes.System);
        var all = (await Recorded.ListAsync(_dir)).ToDictionary(e => e.Name);
        Assert.Equal(["file", "folder", "hidden", "junction"], all.Keys.Order());
        Assert.Equal(new FileEntry("file", FileKind.File, 5, new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero)), all["file"]);
        Assert.Equal(FileKind.Directory, all["folder"].Kind);
        Assert.Equal(FileKind.Symlink, all["junction"].Kind);
        Assert.Equal((true, false), (all["hidden"].IsHidden, all["file"].IsHidden));
        Assert.Equal(FileKind.Symlink, (await Recorded.FindAsync(P("junction")))!.Kind);
    }

    [Fact]
    public async Task Makes_an_empty_file_and_replaces_none()
    {
        await Recorded.MakeFileAsync(P("new"));
        Assert.Equal(0, new FileInfo(P("new")).Length);
        File.WriteAllText(P("there"), "old");
        await Expect.Error(ErrorKind.AlreadyExists, () => Recorded.MakeFileAsync(P("there")));
        Assert.Equal("old", File.ReadAllText(P("there")));
    }

    [Fact]
    public async Task Drives_are_the_top()
    {
        var root = Path.GetPathRoot(_dir)!;
        Assert.Contains(await Recorded.ListAsync(LocalSource.Drives), d => d.Name == root && d.IsDirectory);
        Assert.Equal(LocalSource.Drives, Recorded.Parent(root));
        Assert.Equal(root, Recorded.Parent(Recorded.Join(root, "x")));
        Assert.Equal(root, Recorded.Join(LocalSource.Drives, root));
        Assert.Equal(root, Recorded.LastComponent(root));
        Assert.Equal("x", Recorded.LastComponent(root + @"x\"));
    }

    [Fact]
    public async Task Errors_are_precise()
    {
        await Expect.Error(ErrorKind.NoSuchFile, () => Recorded.ListAsync(P("none")));
        await Expect.Error(ErrorKind.NoSuchFile, () => Recorded.RemoveFileAsync(P("none")));
        await Expect.Error(ErrorKind.NoSuchFile, () => Recorded.RemoveRecursiveAsync(P("none")));
        await Expect.Error(ErrorKind.NoSuchFile, () => Recorded.RenameAsync(P("none"), P("x")));
        await Expect.Error(ErrorKind.Local, () => Recorded.FindAsync("relative"));
        Assert.Null(await Recorded.FindAsync(P("none")));
        File.WriteAllText(P("f"), "");
        await Expect.Error(ErrorKind.AlreadyExists, () => Recorded.MakeDirectoryAsync(P("f")));
        Directory.CreateDirectory(P("d"));
        await Expect.Error(ErrorKind.Local, () => Recorded.RemoveFileAsync(P("d")));
        Assert.Empty(_recorder.Asked);
    }

    // Linux tools and network drives can leave such names. Windows itself takes "x." for "x".
    [Fact]
    public async Task A_name_ending_with_a_dot_or_space_never_acts_on_another_file()
    {
        const string raw = @"\\?\";
        File.WriteAllText(P("x"), "plain"); File.WriteAllText(raw + P("x."), "dot"); File.WriteAllText(raw + P("x "), "space"); Directory.CreateDirectory(P("d")); File.WriteAllText(P(@"d\in"), "");
        try
        {
            Assert.Equal(["d", "x", "x ", "x."], (await Real.ListAsync(_dir)).Select(e => e.Name).Order(StringComparer.Ordinal));
            foreach (var name in new[] { "x.", "x " })
            {
                await Expect.Error(ErrorKind.Local, () => Real.FindAsync(P(name)));
                await Expect.Error(ErrorKind.Local, () => Real.RemoveFileAsync(P(name)));
                await Expect.Error(ErrorKind.Local, () => Real.RemoveRecursiveAsync(P(name)));
                await Expect.Error(ErrorKind.Local, () => Real.RenameAsync(P(name), P("y")));
            }
            await Expect.Error(ErrorKind.Local, () => Real.ListAsync(P("d.")));
            await Expect.Error(ErrorKind.Local, () => Real.IsFolderAsync(P("d ")));
            Assert.Equal("plain", File.ReadAllText(P("x")));
        }
        finally { File.Delete(raw + P("x.")); File.Delete(raw + P("x ")); }
    }

    [Fact]
    public async Task Make_and_rename()
    {
        await Recorded.MakeDirectoryAsync(P("d")); File.WriteAllText(P("f"), "f"); File.WriteAllText(P("g"), "g");
        await Expect.Error(ErrorKind.AlreadyExists, () => Recorded.RenameAsync(P("f"), P("g")));
        await Expect.Error(ErrorKind.AlreadyExists, () => Recorded.RenameAsync(P("d"), P("g")));
        await Expect.Error(ErrorKind.Local, () => Recorded.RenameAsync(P("f"), P("x:y")));
        await Recorded.RenameAsync(P("f"), P("F"));
        await Recorded.RenameAsync(P("d"), P("D"));
        await Recorded.RenameAsync(P("D"), P("e"));
        Assert.Equal(["F", "e", "g"], (await Recorded.ListAsync(_dir)).Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.Equal("g", File.ReadAllText(P("g")));
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Users")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData("")]
    public async Task Dangerous_deletes_never_reach_the_remover(string path)
    {
        Assert.Contains("was not deleted", (await Expect.Error(ErrorKind.Local, () => Recorded.RemoveRecursiveAsync(path))).Message);
        await Expect.Error(ErrorKind.Local, () => Recorded.RemoveRecursiveAsync(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        Assert.Empty(_recorder.Asked);
    }

    // What Windows would say is made up, and the remover only records, so no real drive is touched.
    [Fact]
    public async Task A_folder_at_the_top_of_another_drive_goes_when_its_full_path_was_agreed_to()
    {
        var found = new LocalSource.TopFolder(FileAttributes.Directory, DriveType.Fixed, @"\\?\Q:\old");
        var source = new LocalSource(_recorder) { Look = _ => found };
        Assert.Contains("only in the file list", (await Expect.Error(ErrorKind.Local, () => source.RemoveRecursiveAsync(@"Q:\old"))).Message);
        await Expect.Error(ErrorKind.Local, () => source.RemoveRecursiveAsync(@"Q:\", namedInFull: true));
        found = found with { Attributes = FileAttributes.Directory | FileAttributes.System };
        Assert.Contains("marked it as a system folder", (await Expect.Error(ErrorKind.Local, () => source.RemoveRecursiveAsync(@"Q:\old", namedInFull: true))).Message);
        Assert.Empty(_recorder.Asked);
        found = found with { Attributes = FileAttributes.Directory };
        await source.RemoveRecursiveAsync(@"Q:\old", namedInFull: true);
        Assert.Equal([@"Q:\old"], _recorder.Asked);
    }

    [Fact]
    public void Windows_tells_about_the_folder_it_runs_from()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var found = Recorded.Look(windows);
        Assert.Equal((DriveType.Fixed, true), (found.Drive, found.Attributes.HasFlag(FileAttributes.Directory)));
        Assert.Equal(@"\\?\" + windows, found.RealPath, ignoreCase: true);
    }

    [Fact]
    public async Task Allowed_deletes_do_reach_the_remover()
    {
        Directory.CreateDirectory(P("d")); File.WriteAllText(P("f"), "");
        await Recorded.RemoveRecursiveAsync(P("d")); await Recorded.RemoveRecursiveAsync(P("f")); await Recorded.RemoveFileAsync(P("f"));
        Assert.Equal([P("d"), P("f"), P("f")], _recorder.Asked);
    }

    [Fact]
    public async Task Deleting_removes_links_never_what_they_point_at()
    {
        Directory.CreateDirectory(P("keep")); File.WriteAllText(P("keep", "k"), "");
        Directory.CreateDirectory(P("tree", "sub")); Junction.Create(P("tree", "sub", "j"), P("keep"));
        Junction.Create(P("j1"), P("keep")); Junction.Create(P("j2"), P("keep"));
        await Real.RemoveRecursiveAsync(P("tree"));
        await Real.RemoveRecursiveAsync(P("j1"));
        await Real.RemoveFileAsync(P("j2"));
        Assert.Equal(["keep"], (await Real.ListAsync(_dir)).Select(e => e.Name));
        Assert.True(File.Exists(P("keep", "k")));
    }
}

public sealed class RemoteSourceTests(TestServer server) : IClassFixture<TestServer>
{
    [Fact]
    public async Task Dangerous_deletes_never_reach_the_server_and_allowed_ones_do()
    {
        var asked = new List<string>();
        var source = new RemoteSource(server.Session, "x", (p, _) => { asked.Add(p); return Task.CompletedTask; });
        foreach (var path in new[] { "/", "/etc", "/home", "/home/tester", "/home/tester/", "/home/tester/../tester", "relative/x" })
            Assert.Contains("was not deleted", (await Expect.Error(ErrorKind.Local, () => source.RemoveRecursiveAsync(path))).Message);
        Assert.Empty(asked);
        await source.RemoveRecursiveAsync("/home/tester/some");
        Assert.Equal(["/home/tester/some"], asked);
    }

    // Each in a jail of its own in the container: a server that shows the user one folder as "/".
    [Fact]
    public async Task A_folder_below_a_root_of_the_users_own_goes_when_its_full_path_was_agreed_to()
    {
        var jail = OtpServer.NewJail("mkdir -p data/in keep && touch data/in/x keep/k");
        try
        {
            await using var s = new SftpSession(OtpServer.Settings(jail, null, OtpServer.Key));
            await s.ConnectAsync();
            var source = new RemoteSource(s, "x");
            Assert.Equal("/", await source.HomeDirectoryAsync());
            Assert.Contains("only in the file list", (await Expect.Error(ErrorKind.Local, () => source.RemoveRecursiveAsync("/data"))).Message);
            await source.RemoveRecursiveAsync("/data", namedInFull: true);
            Assert.Equal(["keep"], (await source.ListAsync("/")).Select(e => e.Name));
            await Expect.Error(ErrorKind.Local, () => source.RemoveRecursiveAsync("/", namedInFull: true));
            await source.MakeDirectoryAsync("/etc");
            Assert.Contains("clearly your own", (await Expect.Error(ErrorKind.Local, () => source.RemoveRecursiveAsync("/keep", namedInFull: true))).Message);
            Assert.NotNull(await source.FindAsync("/keep/k"));
        }
        finally { OtpServer.RemoveJail(jail); }
    }

    [Fact]
    public async Task A_root_that_cannot_be_read_or_is_not_the_start_keeps_its_folders()
    {
        var jail = OtpServer.NewJail("mkdir keep && chmod 711 .", root: false);
        try
        {
            var asked = new List<string>();
            await using var s = new SftpSession(OtpServer.Settings(jail, null, OtpServer.Key));
            await s.ConnectAsync();
            await Expect.Error(ErrorKind.PermissionDenied, () => s.ListAsync("/"));
            foreach (var session in new[] { s, server.Session })
                Assert.Contains("clearly your own", (await Expect.Error(ErrorKind.Local, () => new RemoteSource(session, "x", (p, _) => { asked.Add(p); return Task.CompletedTask; }).RemoveRecursiveAsync("/keep", namedInFull: true))).Message);
            Assert.Empty(asked);
        }
        finally { OtpServer.RemoveJail(jail); }
    }

    [Fact]
    public async Task Hides_names_with_line_breaks_and_can_delete_for_real()
    {
        var source = new RemoteSource(server.Session, "x");
        var dir = source.Join(server.Remote, "d");
        await source.MakeDirectoryAsync(dir);
        TestServer.Shell($"cd {dir} && touch ok 'a\\b' \"$(printf 'x\\ny')\"");
        Assert.Equal(["a\\b", "ok"], (await source.ListAsync(dir)).Select(e => e.Name).Order());
        await source.RemoveRecursiveAsync(dir);
        Assert.Null(await source.FindAsync(dir));
    }
}
