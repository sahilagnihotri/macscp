using System.Security.AccessControl;
using System.Security.Principal;
using MacSCP.App.Models;
using MacSCP.Core.Files;
using MacSCP.Core.Tests;

namespace MacSCP.App.Tests;

/// <summary>New file, move to another folder, select by name, size and rights of a tree, bookmarks.</summary>
public sealed class CommandTests(TestServer server) : MainTestBase(server), IClassFixture<TestServer>
{
    [Fact]
    public Task Creates_empty_files_on_both_sides_and_replaces_none() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"printf old > {m.Remote.Path}/there");
        File.WriteAllText(Path.Combine(m.Local.Path, "here"), "old");
        foreach (var (pane, taken) in new[] { (m.Remote, "there"), (m.Local, "here") })
        {
            _dialogs.OnText = _ => "new.txt";
            await m.NewFileAsync(pane);
            Assert.Equal(0, Row(pane, "new.txt").Entry.Size);
            _dialogs.OnText = _ => taken;
            await m.NewFileAsync(pane);
            Assert.Contains($"Cannot create \"{taken}\"", _dialogs.Errors[^1]);
        }
        Assert.Equal(2, _dialogs.Errors.Count);
        Assert.Equal(("old", "old"), (TestServer.Shell($"cat {m.Remote.Path}/there"), File.ReadAllText(Path.Combine(m.Local.Path, "here"))));
    });

    [Fact]
    public Task Moves_to_another_folder_of_the_server_and_replaces_nothing() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path} && mkdir -p into d/e && printf 1 > a && printf 2 > b && printf 3 > into/b && ln -s into way");
        await m.Remote.RefreshAsync();
        IReadOnlyList<Row> Rows(params string[] names) => [.. names.Select(n => Row(m.Remote, n))];
        _dialogs.OnText = _ => "into";   // From the folder on screen.
        await m.MoveToAsync(m.Remote, [Row(m.Remote, ".."), .. Rows("a", "b", "d")]);
        Assert.Contains("b", Assert.Single(_dialogs.Errors));
        Assert.Equal("b into way a b d 32", TestServer.Shell($"cd {m.Remote.Path} && echo $(ls) $(ls into) $(cat into/b b)"));
        Assert.DoesNotContain(m.Remote.Rows, r => r.Name == "a");

        _dialogs.OnText = _ => "nowhere";
        await m.MoveToAsync(m.Remote, Rows("b"));
        _dialogs.OnText = _ => "into/d";
        await m.MoveToAsync(m.Remote, Rows("into"));   // Into itself.
        Assert.Contains("into itself", _dialogs.Errors[^1]);
        Assert.Equal(3, _dialogs.Errors.Count);
        _dialogs.OnText = _ => "way/d";   // Through a link it goes where the link leads.
        await m.MoveToAsync(m.Remote, Rows("b"));
        Assert.Equal("b e", TestServer.Shell($"cd {m.Remote.Path} && echo $(ls into/d)"));
    });

    [Fact]
    public Task Moves_nothing_out_of_a_folder_that_was_swapped() => WithAsync(async (m, _) =>
    {
        var root = m.Remote.Path;
        TestServer.Shell($"cd {root} && mkdir open private to && touch open/f private/f");
        await m.Remote.GoAsync(root + "/open");
        _dialogs.OnText = _ => { TestServer.Shell($"cd {root} && mv open old && ln -s private open"); return root + "/to"; };
        await m.MoveToAsync(m.Remote, [Row(m.Remote, "f")]);
        Assert.Contains("no longer the one", Assert.Single(_dialogs.Errors));
        Assert.Equal("f f", TestServer.Shell($"cd {root} && echo $(ls old) $(ls private) $(ls to)"));
    });

    [Fact]
    public Task Moves_on_this_PC() => WithAsync(async (m, _) =>
    {
        foreach (var d in new[] { "Into", @"In\deep" }) Directory.CreateDirectory(Path.Combine(m.Local.Path, d));
        File.WriteAllText(Path.Combine(m.Local.Path, "a"), "1");
        await m.Local.RefreshAsync();
        _dialogs.OnText = _ => @"into";
        await m.MoveToAsync(m.Local, [Row(m.Local, "a"), Row(m.Local, "Into"), Row(m.Local, "In")]);
        Assert.Contains("into itself", Assert.Single(_dialogs.Errors));
        Assert.Equal("1", File.ReadAllText(Path.Combine(m.Local.Path, "Into", "a")));
        Assert.True(Directory.Exists(Path.Combine(m.Local.Path, @"Into\In\deep")));
        Assert.Equal(["Into"], m.Local.Rows.Where(r => !r.IsParent).Select(r => r.Name));
        _dialogs.OnText = _ => ".";   // Where it is already.
        await m.MoveToAsync(m.Local, [Row(m.Local, "Into")]);
        Assert.Single(_dialogs.Errors);
    });

    [Fact]
    public Task Selects_by_name() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path} && touch a.txt b.TXT c.csv && mkdir d.txt");
        await m.Remote.RefreshAsync();
        m.Remote.SelectRequested += (names, _) => m.Remote.Select(m.Remote.Rows.Where(r => names.Contains(r.Name)));   // What the list does.
        string Selected() => string.Join(' ', m.Remote.Selected.Select(r => r.Name));
        m.Remote.Select([Row(m.Remote, "c.csv")]);
        _dialogs.OnText = p => { Assert.NotNull(p(" ;")); Assert.Null(p("*.txt")); return "*.txt"; };
        m.SelectByName(m.Remote, add: true);
        Assert.Equal("a.txt b.TXT c.csv", Selected());
        _dialogs.OnText = _ => "b*";
        m.SelectByName(m.Remote, add: false);
        Assert.Equal("a.txt c.csv", Selected());
        MainModel.InvertSelection(m.Remote);
        Assert.Equal("d.txt b.TXT", Selected());
    });

    [Fact]
    public Task Shows_the_size_of_folders_and_changes_the_rights_in_them() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path} && mkdir -p d/e && printf 12345 > d/e/f && printf 123 > g && chmod 600 g d/e/f && chmod 700 . d d/e");
        await m.Remote.RefreshAsync();
        FileProperties? shown = null;
        _dialogs.OnProperties = p => { shown = p; return new Rights(Convert.ToInt32("644", 8), Inside: true); };
        await m.PropertiesAsync(m.Remote, [Row(m.Remote, "d"), Row(m.Remote, "g")]);
        Assert.Empty(_dialogs.Errors);
        Assert.Equal("755 755 644 644", TestServer.Shell($"cd {m.Remote.Path} && echo $(stat -c %a d d/e d/e/f g)"));
        var said = new List<string>();
        await shown!.Measure!(said.Add, default);
        Assert.Equal("8 B in 2 files and 2 folders", said[^1]);

        _dialogs.OnProperties = p => { shown = p; return null; };
        await m.PropertiesAsync(m.Remote, [Row(m.Remote, "g")]);
        Assert.Equal((null, false), (shown!.Measure, shown.HasInside));
        // A folder that is shut is opened before what is inside it.
        TestServer.Shell($"chmod 000 {m.Remote.Path}/d");
        _dialogs.OnProperties = _ => new Rights(Convert.ToInt32("640", 8), Inside: true);
        await m.PropertiesAsync(m.Remote, [Row(m.Remote, "d")]);
        Assert.Empty(_dialogs.Errors);
        Assert.Equal("750 750 640", TestServer.Shell($"cd {m.Remote.Path} && echo $(stat -c %a d d/e d/e/f)"));
        // Only the folder itself, and a folder that shuts.
        _dialogs.OnProperties = _ => Convert.ToInt32("711", 8);
        await m.PropertiesAsync(m.Remote, [Row(m.Remote, "d")]);
        Assert.Equal("711 750", TestServer.Shell($"cd {m.Remote.Path} && echo $(stat -c %a d d/e)"));
        _dialogs.OnProperties = _ => new Rights(Convert.ToInt32("200", 8), Inside: true);
        await m.PropertiesAsync(m.Remote, [Row(m.Remote, "d")]);
        Assert.Empty(_dialogs.Errors);
        Assert.Equal("200 200 200", TestServer.Shell($"cd {m.Remote.Path} && stat -c %a d && chmod 700 d && stat -c %a d/e && chmod 700 d/e && stat -c %a d/e/f").Replace('\n', ' '));
    });

    [Fact]
    public Task Asks_before_the_rights_change_in_a_folder_others_can_write_to() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path} && mkdir d && touch d/f && chmod 600 d/f && chmod 700 d && chmod 777 .");
        await m.Remote.RefreshAsync();
        _dialogs.OnProperties = _ => new Rights(Convert.ToInt32("644", 8), Inside: true);
        _dialogs.OnConfirm = t => false;
        await m.PropertiesAsync(m.Remote, [Row(m.Remote, "d")]);
        Assert.Contains("Other users", Assert.Single(_dialogs.Said));
        Assert.Equal("700 600", TestServer.Shell($"cd {m.Remote.Path} && echo $(stat -c %a d d/f)"));
        // The same when only the chosen folder is open to others.
        TestServer.Shell($"cd {m.Remote.Path} && chmod 755 . && chmod 777 d");
        await m.PropertiesAsync(m.Remote, [Row(m.Remote, "d")]);
        Assert.Equal(2, _dialogs.Said.Count);
        Assert.Equal("777 600", TestServer.Shell($"cd {m.Remote.Path} && echo $(stat -c %a d d/f)"));
    });

    [Fact]
    public Task Root_is_warned_about_folders_of_someone_else() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path} && mkdir theirs roots && chmod 755 theirs roots");
        TestServer.Shell($"chown root {m.Remote.Path}/roots", "root");
        await using var root = await server.ConnectAsRootAsync();
        var source = new RemoteSource(root, "x");
        Assert.True(await MainModel.IsSharedAsync(source, m.Remote.Path + "/theirs"));
        Assert.False(await MainModel.IsSharedAsync(source, m.Remote.Path + "/roots"));
        Assert.False(await MainModel.IsSharedAsync(m.Remote.Source!, m.Remote.Path + "/theirs"));   // Our own.
        TestServer.Shell($"mkdir {m.Remote.Path}/shut && chmod 000 {m.Remote.Path}/shut");
        Assert.True(await MainModel.IsSharedAsync(m.Remote.Source!, m.Remote.Path + "/shut/in"));   // Nobody can say.
        TestServer.Shell($"chmod 700 {m.Remote.Path}/shut");
    });

    [Fact]
    public Task Remembers_folders_for_each_server() => WithAsync(async (m, _) =>
    {
        var (here, there) = (m.Local.Path, m.Remote.Path);
        Assert.Empty(m.BookmarksOf(m.Remote));
        m.ToggleBookmark(m.Remote); m.ToggleBookmark(m.Local);
        Assert.Equal([there], m.BookmarksOf(m.Remote));
        Assert.Equal([here], m.BookmarksOf(m.Local));
        var again = new Bookmarks(Path.Combine(m.Profile.Folder, "bookmarks.json"));   // Another window.
        again.Toggle(Bookmarks.ThisPC, @"C:\");
        m.ToggleBookmark(m.Local);
        Assert.Equal([@"C:\"], m.BookmarksOf(m.Local));
        Assert.Empty(again.For(Bookmarks.Place(m.Site! with { Username = "other" })));

        var file = Path.Combine(m.Profile.Folder, "bookmarks.json");
        // Cannot be read but could be replaced, and that must not happen.
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        var rights = new FileInfo(file).GetAccessControl();
        rights.AddAccessRule(rule); new FileInfo(file).SetAccessControl(rights);
        m.ToggleBookmark(m.Local);
        rights = new FileInfo(file).GetAccessControl();
        rights.RemoveAccessRule(rule); new FileInfo(file).SetAccessControl(rights);
        Assert.Contains("not saved", Assert.Single(_dialogs.Errors));
        Assert.Equal([there], m.BookmarksOf(m.Remote));
        File.WriteAllText(file, "{ broken");
        Assert.Empty(m.BookmarksOf(m.Remote));
        Assert.Equal("{ broken", File.ReadAllText(file + ".damaged"));
        await Task.CompletedTask;
    });
}
