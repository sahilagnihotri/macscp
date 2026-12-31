using MacSCP.Core.Files;

namespace MacSCP.Core.Tests;

public sealed class NamePatternTests
{
    [Theory]
    [InlineData("*.txt", "A.TXT", false, true)]
    [InlineData("*.txt; b?", "b1", false, true)]
    [InlineData("*.txt,b?", "b12", false, false)]
    [InlineData("*.*", "Makefile", false, true)]   // As in Windows.
    [InlineData("*.*", "folder", true, false)]
    [InlineData("old*/", "Old1", true, true)]
    [InlineData(@"old*\", "old1", false, false)]
    [InlineData("[ab]*", "a", false, false)]   // Brackets are only brackets.
    public void Matches_names(string pattern, string name, bool folder, bool expected) =>
        Assert.Equal(expected, new NamePattern(pattern).Matches(new(name, folder ? FileKind.Directory : FileKind.File, 0, default)));

    [Theory]
    [InlineData("")]
    [InlineData(" ; ,")]
    [InlineData("/")]
    public void Nothing_is_no_pattern(string text) => Assert.True(new NamePattern(text).IsEmpty);
}

public sealed class FileTreeTests(TestServer server) : IClassFixture<TestServer>
{
    private RemoteSource Source => new(server.Session, "x");
    private static int Octal(string s) => Convert.ToInt32(s, 8);
    private string Rights(string root) => TestServer.Shell($"cd {root} && find . -mindepth 1 | sort | xargs stat -c '%n %a' | tr '\\n' ' '").Trim();

    [Fact]
    public async Task Counts_everything_below_and_follows_no_link()
    {
        var root = $"{server.Remote}/count";
        TestServer.Shell($"mkdir -p {root}/a/b {root}/shut && cd {root} && printf 12345 > a/f && printf 123 > a/b/g && printf 1 > top && ln -s .. a/up && printf 99999 > shut/h && chmod 000 shut");
        try
        {
            var reports = new List<TreeSize>();
            var size = await FileTree.MeasureAsync(Source, root, await Source.ListAsync(root), new Direct(reports.Add));
            Assert.Equal(new TreeSize(9, 4, 3, 1), size);   // The link counts as a file without a size.
            Assert.Equal(size, reports[^1]);
            using var stop = new CancellationTokenSource(); stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await FileTree.MeasureAsync(Source, root, await Source.ListAsync(root), null, stop.Token));
        }
        finally { TestServer.Shell($"chmod 700 {root}/shut"); }
    }

    [Fact]
    public async Task Counts_on_this_PC_too()
    {
        var root = Path.Combine(server.Local, "count");
        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        File.WriteAllText(Path.Combine(root, "a", "b", "f"), "1234");
        Junction.Create(Path.Combine(root, "a", "round"), root);
        var here = new LocalSource(new PermanentRemover());
        Assert.Equal(new TreeSize(4, 2, 2, 0), await FileTree.MeasureAsync(here, root, await here.ListAsync(root)));
    }

    [Theory]
    [InlineData("644", "755")]
    [InlineData("600", "700")]
    [InlineData("750", "750")]
    [InlineData("200", "200")]
    public void Folders_can_be_opened_by_who_may_read_them(string mode, string folder) => Assert.Equal(Octal(folder), FileTree.FolderMode(Octal(mode)));

    [Fact]
    public async Task Rights_of_a_tree_change_but_not_what_links_point_at()
    {
        var root = $"{server.Remote}/rights";
        // Links lead only to what belongs to this test, because code with a defect follows them.
        TestServer.Shell($"mkdir -p {root}/tree/in/deep {root}/outside && cd {root} && chmod 705 outside && printf v > victim && chmod 604 victim && touch tree/f tree/in/deep/g && ln -s ../../victim tree/in/link && ln -s ../outside tree/out && chmod 711 tree tree/in tree/in/deep");
        var (changed, problems) = await FileTree.ChangeRightsAsync(Source, root + "/tree", Octal("640"));
        Assert.Empty(problems);
        Assert.Equal(5, changed);
        Assert.Equal("./f 640 ./in 750 ./in/deep 750 ./in/deep/g 640", Rights(root + "/tree").Replace("./in/link 777 ", "").Replace(" ./out 777", ""));
        Assert.Equal("604 705 750", TestServer.Shell($"cd {root} && echo $(stat -c %a victim outside tree)"));
        // Without the right to open them, folders have to come last.
        (changed, problems) = await FileTree.ChangeRightsAsync(Source, root + "/tree", Octal("240"));
        Assert.Equal((5, ""), (changed, string.Join(" / ", problems)));
        TestServer.Shell($"chmod 700 {root}/tree && chmod 700 {root}/tree/in && chmod 700 {root}/tree/in/deep");
        Assert.Equal("240", TestServer.Shell($"stat -c %a {root}/tree/in/deep/g"));
        // And folders that were shut open first.
        TestServer.Shell($"chmod 000 {root}/tree/in/deep");
        (changed, problems) = await FileTree.ChangeRightsAsync(Source, root + "/tree", Octal("644"));
        Assert.Equal((5, ""), (changed, string.Join(" / ", problems)));
    }

    [Fact]
    public async Task One_that_refuses_does_not_stop_the_others()
    {
        var root = $"{server.Remote}/mixed";
        TestServer.Shell($"mkdir {root} && cd {root} && touch a z && touch \"$(printf 'two\\nlines')\" && chmod 600 *");
        TestServer.Shell($"touch {root}/foreign", "root");
        var (changed, problems) = await FileTree.ChangeRightsAsync(Source, root, Octal("644"));
        Assert.Equal((3, 2), (changed, problems.Count));
        Assert.Contains("line break", problems[0]); Assert.Contains("foreign", problems[1]);
        Assert.Equal("644 644", TestServer.Shell($"cd {root} && echo $(stat -c %a a z)"));
    }

    [Theory, InlineData(false), InlineData(true)]   // Chosen itself, it is the server that says no.
    public async Task A_folder_of_someone_else_is_not_entered(bool itself)
    {
        var root = $"{server.Remote}/theirs{itself}";
        TestServer.Shell($"mkdir -p {root}/theirs && touch {root}/theirs/mine && chmod 755 {root} {root}/theirs && chmod 600 {root}/theirs/mine");
        TestServer.Shell($"chown root {root}/theirs", "root");   // Its owner could put a link in the place of the file at any time.
        try
        {
            var (changed, problems) = await FileTree.ChangeRightsAsync(Source, itself ? root + "/theirs" : root, Octal("755"));
            Assert.Contains("theirs", Assert.Single(problems));
            Assert.Equal(itself ? 0 : 1, changed);
            Assert.Equal("755 600", TestServer.Shell($"cd {root}/theirs && echo $(stat -c %a . mine)"));
        }
        finally { TestServer.Shell($"chown tester {root}/theirs", "root"); }
    }

    [Fact]
    public async Task Root_enters_a_folder_of_someone_else_only_when_it_is_chosen_itself()
    {
        var root = $"{server.Remote}/asroot";
        TestServer.Shell($"mkdir -p {root}/theirs && touch {root}/theirs/f {root}/g && chmod 700 {root} {root}/theirs && chmod 600 {root}/theirs/f {root}/g");
        TestServer.Shell($"chown root {root} {root}/g", "root");
        try
        {
            await using var session = await server.ConnectAsRootAsync();
            var source = new RemoteSource(session, "x");
            var (changed, problems) = await FileTree.ChangeRightsAsync(source, root, Octal("755"));
            Assert.Contains("theirs belongs to someone else", Assert.Single(problems));
            Assert.Equal(2, changed);
            Assert.Equal("700 600", TestServer.Shell($"cd {root}/theirs && echo $(stat -c %a . f)"));
            (changed, problems) = await FileTree.ChangeRightsAsync(source, root + "/theirs", Octal("755"));
            Assert.Empty(problems);
            Assert.Equal((2, "755 755"), (changed, TestServer.Shell($"cd {root}/theirs && echo $(stat -c %a . f)")));
        }
        finally { TestServer.Shell($"chown tester {root}", "root"); }
    }

    [Fact]
    public async Task Special_rights_of_a_folder_never_reach_a_file()
    {
        var root = $"{server.Remote}/special";
        TestServer.Shell($"mkdir -p {root}/own {root}/plain && cd {root} && touch f own/g && chmod 755 plain f own/g && chmod 1777 own && chmod 2755 .");
        var (_, problems) = await FileTree.ChangeRightsAsync(Source, root, Octal("2750"));
        Assert.Empty(problems);
        Assert.Equal("./f 750 ./own 1750 ./own/g 750 ./plain 750", Rights(root));
        Assert.Equal("2750", TestServer.Shell($"stat -c %a {root}"));
    }

    [Theory]
    [InlineData("777", "777", "755")]   // Nobody else writes meanwhile.
    [InlineData("700", "777", "700")]   // Not opened to others before the end.
    [InlineData("755", "700", "700")]   // Shut to others at once.
    [InlineData("000", "200", "500")]
    [InlineData("3775", "755", "3755")]
    public void Nobody_else_can_write_to_a_folder_while_it_is_worked_on(string before, string after, string during) =>
        Assert.Equal(Octal(during), FileTree.WhileInside(Octal(before), Octal(after)));

    [Fact]
    public async Task A_folder_open_to_all_is_shut_to_others_until_all_is_done()
    {
        var root = $"{server.Remote}/open";
        TestServer.Shell($"mkdir -p {root}/tree/in && cd {root} && (cd tree/in && touch $(seq 100)) && chmod 777 tree tree/in");
        var watch = Task.Run(() => TestServer.Shell($"cd {root} && touch started && (while [ ! -e done ]; do echo $(stat -c %a tree tree/in); done) | sort -u | tr '\\n' ','"));
        while (TestServer.Shell($"ls {root}").Contains("started") == false) await Task.Delay(50);
        try { Assert.Empty((await FileTree.ChangeRightsAsync(Source, root + "/tree", Octal("666"))).Problems); }
        finally { TestServer.Shell($"touch {root}/done"); }
        Assert.Contains("755 755", await watch);
        Assert.Equal("777 777", TestServer.Shell($"cd {root} && echo $(stat -c %a tree tree/in)"));
    }

    private sealed class Direct(Action<TreeSize> act) : IProgress<TreeSize> { public void Report(TreeSize value) => act(value); }
}
