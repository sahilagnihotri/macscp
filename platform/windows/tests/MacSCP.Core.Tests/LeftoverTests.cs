using MacSCP.Core.Editing;
using MacSCP.Core.Files;

namespace MacSCP.Core.Tests;

/// <summary>What the next start does with the copies of an app that ended without tidying up. "Ended" here means that its lock is gone.</summary>
public sealed class LeftoverTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("macscp-left-").FullName;
    private readonly DateTime _time = new(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private readonly EditFolder _folder;
    private readonly FileEntry _entry = new("a.txt", FileKind.File, 3, new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly EditOrigin _origin = new("example.org", 2022, "me");
    private int _saves;
    public LeftoverTests() => _folder = new(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private EditedFile Opened(string text = "one")
    {
        var f = _folder.Open("/srv/a.txt", _entry, _origin);
        File.WriteAllText(f.LocalPath, text); File.SetLastWriteTimeUtc(f.LocalPath, _time);
        f.Arrived();
        return f;
    }
    private void Save(EditedFile f, string text) { File.WriteAllText(f.LocalPath, text); File.SetLastWriteTimeUtc(f.LocalPath, _time.AddSeconds(++_saves)); }
    private static void Send(EditedFile f) { f.Check(); Assert.NotNull(f.Check()); }
    private static void End(EditedFile f) => f.Note.Dispose();
    private string[] All => Directory.GetFileSystemEntries(_root);

    private void OnlyFound(string folder)
    {
        var found = _folder.FindLeftovers();
        try { Assert.Equal([folder], found.Select(l => l.Folder)); }
        finally { foreach (var l in found) l.Dispose(); }
    }

    [Fact]
    public void A_copy_the_server_has_is_deleted_quietly()
    {
        var f = Opened();
        File.SetLastWriteTimeUtc(f.LocalPath, _time.AddDays(1));   // The content counts, not the time.
        End(f);
        Assert.Empty(_folder.FindLeftovers());
        Assert.Empty(All);
    }

    [Fact]
    public void A_changed_copy_is_returned_until_the_user_keeps_it()
    {
        var f = Opened();
        Save(f, "two");
        End(f);
        var l = Assert.Single(_folder.FindLeftovers());
        Assert.Equal((f.Folder, "a.txt", _origin, "/srv/a.txt"), (l.Folder, l.Name, l.Origin!, l.RemotePath!));
        Assert.Equal(_time.AddSeconds(1), l.Modified.UtcDateTime);
        Assert.False(l.HoldsLinks);
        Assert.Empty(_folder.FindLeftovers());   // Another app that starts now does not ask about the same one.
        l.Dispose();   // No answer.
        l = Assert.Single(_folder.FindLeftovers());
        l.Keep();
        Assert.Empty(_folder.FindLeftovers());
        Assert.Equal("two", File.ReadAllText(f.LocalPath));
        Directory.Delete(f.Folder, true);   // By hand, later.
        Assert.Empty(_folder.FindLeftovers());
        Assert.Empty(All);
    }

    private EditedFile Changed(EditOrigin origin)
    {
        var f = _folder.Open("/srv/a.txt", _entry with { Permissions = 0x1A0, Owner = (1000, 100) }, origin);
        File.WriteAllText(f.LocalPath, "one"); File.SetLastWriteTimeUtc(f.LocalPath, _time);
        f.Arrived();
        Save(f, "two"); End(f);
        return f;
    }

    private string[] Offered(EditOrigin server, Action<Leftover>? answer = null)
    {
        var found = _folder.FindLeftovers(server);
        foreach (var l in found) { answer?.Invoke(l); l.Dispose(); }
        return [.. found.Select(l => l.Folder)];
    }

    [Fact]
    public void A_login_gets_only_the_copies_of_its_own_server_and_user()
    {
        var f = Changed(_origin);
        var same = Opened(); End(same);   // What the server has goes quietly, but only at its own server.
        foreach (var other in new[] { _origin with { Host = "example.net" }, _origin with { Port = 22 }, _origin with { User = "Me" } }) Assert.Empty(Offered(other));
        Assert.True(File.Exists(same.LocalPath));
        Assert.Equal([f.Folder], Offered(_origin with { Host = "EXAMPLE.org" }));
        Assert.False(Directory.Exists(same.Folder));
    }

    [Fact]
    public void A_copy_that_was_kept_at_the_start_is_offered_after_the_login_until_it_is_kept_there()
    {
        var f = Changed(_origin);
        foreach (var l in _folder.FindLeftovers()) l.Keep();
        Assert.Empty(_folder.FindLeftovers());
        Assert.Equal([f.Folder], Offered(_origin));
        Assert.Equal([f.Folder], Offered(_origin, l => l.Keep(afterLogin: true)));
        Assert.Empty(Offered(_origin));
        Assert.Empty(_folder.FindLeftovers());
        Assert.Equal("two", File.ReadAllText(f.LocalPath));
    }

    [Fact]
    public void A_kept_copy_that_is_what_the_server_has_is_neither_offered_nor_deleted()
    {
        var f = Changed(_origin);
        foreach (var l in _folder.FindLeftovers()) l.Keep();
        File.WriteAllText(f.LocalPath, "one");
        Assert.Empty(Offered(_origin));
        Assert.Equal("one", File.ReadAllText(f.LocalPath));
    }

    [Fact]
    public void A_copy_goes_back_to_the_file_it_came_from_and_replaces_only_what_was_there()
    {
        var f = Changed(_origin);
        foreach (var l in _folder.FindLeftovers()) l.Keep();
        var again = Assert.Single(_folder.FindLeftovers(_origin)).Reopen()!;
        Assert.True(again.HasUnsent);
        var upload = again.Check()!;
        Assert.Equal(new(Transfers.TransferDirection.Upload, f.LocalPath, "/srv/a.txt", Replaces: new(3, _entry.Modified), TargetFolder: "/srv", Like: _entry with { Permissions = 0x1A0, Owner = (1000, 100) }), upload);
        End(again);   // The app ends before it has arrived: the next start asks.
        OnlyFound(f.Folder);
        again = Assert.Single(_folder.FindLeftovers(_origin)).Reopen()!;
        Assert.NotNull(again.Check());
        again.Saved(new(3, _time));
        Assert.True(_folder.Close(again));
        Assert.Empty(All);
    }

    [Fact]
    public void Without_known_rights_a_file_that_is_gone_becomes_a_private_one()
    {
        var f = Changed(_origin);
        var record = f.Folder + ".json";
        File.WriteAllText(record, File.ReadAllText(record).Replace("\"ServerMode\":416,\"ServerUid\":1000,\"ServerGid\":100,", ""));
        Assert.DoesNotContain("ServerMode", File.ReadAllText(record));
        var again = Assert.Single(_folder.FindLeftovers(_origin)).Reopen()!;
        Assert.Equal((0x180, null), (again.Check()!.Like!.Permissions, again.Check()?.Like!.Owner));
        End(again);
    }

    [Theory, InlineData("gone"), InlineData("half"), InlineData("folder is a link"), InlineData("another name")]
    public void What_is_not_surely_the_copy_cannot_be_sent(string what)
    {
        var f = Changed(_origin);
        var away = Directory.CreateDirectory(Path.Combine(_root, "away")).FullName;
        File.WriteAllText(Path.Combine(away, "a.txt"), "secret");
        string record = f.Folder + ".json";
        if (what == "gone") File.Move(f.LocalPath, f.LocalPath + ".bak");
        if (what == "half") File.WriteAllText(record, File.ReadAllText(record).Replace("\"Arrived\":true", "\"Arrived\":false"));
        if (what == "folder is a link") { Directory.Delete(f.Folder, true); Junction.Create(f.Folder, away); }
        if (what == "another name") File.WriteAllText(record, File.ReadAllText(record).Replace("/srv/a.txt", "/srv/b.txt"));
        Assert.Empty(Offered(_origin));
        if (what == "folder is a link") Directory.Delete(f.Folder);
        else if (what != "another name") Assert.Single(Directory.GetFiles(f.Folder));
    }

    [Fact]
    public void A_copy_that_goes_while_the_question_is_open_is_not_sent()
    {
        var f = Changed(_origin);
        var l = Assert.Single(_folder.FindLeftovers(_origin));
        File.Delete(f.LocalPath);
        Assert.Null(l.Reopen());
        l.Dispose();
    }

    [Fact]
    public void The_copies_of_a_running_app_are_left_alone()
    {
        EditedFile same = Opened(), changed = Opened();
        Save(changed, "two");
        Assert.Empty(_folder.FindLeftovers());
        Assert.True(File.Exists(same.LocalPath) && File.Exists(changed.LocalPath));
        // Given up with changes: from then on it is a leftover.
        Assert.False(_folder.Close(changed));
        OnlyFound(changed.Folder);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{\"Arrived\":false}")]
    [InlineData("{ half")]
    [InlineData("{\"Origin\":{\"Host\":\"h\",\"Port\":22,\"User\":\"u\"},\"RemotePath\":\"/srv/..\",\"Arrived\":false}")]
    [InlineData("{\"Origin\":{\"Host\":\"h\",\"Port\":22,\"User\":\"u\"},\"RemotePath\":\"/srv/..\\\\a.txt\",\"Arrived\":false}")]
    public void Without_a_usable_record_nothing_is_deleted(string? record)
    {
        var f = Opened();
        End(f);
        File.Move(f.LocalPath, f.LocalPath + ".x.macscp-part");   // With a good record this one would go.
        File.Delete(f.Folder + ".json");
        if (record is not null) File.WriteAllText(f.Folder + ".json", record);
        var l = Assert.Single(_folder.FindLeftovers());
        Assert.Equal(("a.txt.x.macscp-part", null, null), (l.Name, l.Origin, l.RemotePath));
        l.Keep();
        Assert.Empty(_folder.FindLeftovers());
        Assert.Single(Directory.GetFiles(f.Folder));
    }

    [Fact]
    public void Only_content_the_server_surely_has_counts_as_unchanged()
    {
        var f = Opened();
        Save(f, "two"); Send(f);
        Save(f, "one");   // As it was opened, but "two" may have arrived meanwhile.
        End(f);
        OnlyFound(f.Folder);

        var g = Opened();
        Save(g, "two"); Send(g); g.Saved(new(3, default));
        Save(g, "one");
        End(g);
        Assert.Equal(new[] { f.Folder, g.Folder }.Order(), Found());
        Save(g, "two");
        Assert.Equal([f.Folder], Found());
        Assert.False(Directory.Exists(g.Folder));

        var h = Opened();   // Saved again while the upload ran: what arrived is not what is here.
        Save(h, "two"); Send(h); Save(h, "three"); h.Saved(new(3, default));
        End(h);
        Assert.Equal(new[] { f.Folder, h.Folder }.Order(), Found());

        IEnumerable<string> Found()
        {
            var found = _folder.FindLeftovers();
            foreach (var l in found) l.Dispose();
            return found.Select(l => l.Folder).Order();
        }
    }

    [Fact]
    public void A_failed_upload_that_arrived_later_counts_as_sent()
    {
        var f = Opened();
        Save(f, "two"); Send(f); f.NotSaved();
        f.SavedLater(new(3, _time.AddSeconds(_saves)));
        End(f);
        Assert.Empty(_folder.FindLeftovers());
        Assert.Empty(All);
    }

    [Fact]
    public void A_download_that_did_not_finish_is_removed()
    {
        var f = _folder.Open("/srv/a.txt", _entry, _origin);
        File.WriteAllText(f.LocalPath + ".x.macscp-part", "half");
        var g = _folder.Open("/srv/a.txt", _entry, _origin);
        End(f); End(g);
        Assert.Empty(_folder.FindLeftovers());
        Assert.Empty(All);
    }

    [Fact]
    public void Another_file_beside_the_copy_is_a_reason_to_ask()
    {
        var f = Opened();
        File.WriteAllText(f.LocalPath + ".bak", "of the editor");
        End(f);
        OnlyFound(f.Folder);
        Assert.Equal(2, Directory.GetFiles(f.Folder).Length);
    }

    [Fact]
    public void A_copy_that_is_open_for_writing_is_not_deleted()
    {
        var f = Opened();
        End(f);
        using (File.Open(f.LocalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)) OnlyFound(f.Folder);
        Assert.Equal("one", File.ReadAllText(f.LocalPath));
        Assert.Empty(_folder.FindLeftovers());
        Assert.Empty(All);
    }

    [Fact]
    public void Links_are_not_followed_and_other_names_not_touched()
    {
        var away = Directory.CreateDirectory(Path.Combine(_root, "away")).FullName;
        File.WriteAllText(Path.Combine(away, "a.txt.macscp-part"), "precious");
        // The folder of a copy that became a link, with a record under which its contents would be deleted.
        var f = _folder.Open("/srv/a.txt", _entry, _origin);
        End(f);
        Directory.Delete(f.Folder); Junction.Create(f.Folder, away);
        var g = Opened(); End(g);
        Junction.Create(Path.Combine(g.Folder, "in"), away);
        var l = Assert.Single(_folder.FindLeftovers());
        Assert.Equal(g.Folder, l.Folder);
        Assert.True(l.HoldsLinks);
        l.Dispose();
        Assert.True(File.Exists(g.LocalPath));
        Assert.Equal("precious", File.ReadAllText(Path.Combine(away, "a.txt.macscp-part")));

        var link = Path.Combine(_root, "link"); Junction.Create(link, _root);
        Assert.Empty(new EditFolder(link).FindLeftovers());
        Directory.Delete(link); Directory.Delete(f.Folder); Directory.Delete(Path.Combine(g.Folder, "in"));
        Assert.Empty(new EditFolder(Path.Combine(_root, "none")).FindLeftovers());
    }
}
