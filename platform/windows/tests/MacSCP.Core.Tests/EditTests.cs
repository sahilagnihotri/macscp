using MacSCP.Core.Editing;
using MacSCP.Core.Files;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Tests;

public sealed class EditFolderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("macscp-edit-").FullName;
    private readonly DateTime _time = new(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private readonly EditFolder _folder;
    private readonly FileEntry _entry = new("a.txt", FileKind.File, 3, new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private int _saves;
    public EditFolderTests() => _folder = new(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private EditedFile Opened()
    {
        var f = _folder.Open("/srv/a.txt", _entry);
        File.WriteAllText(f.LocalPath, "one"); File.SetLastWriteTimeUtc(f.LocalPath, _time);
        Assert.Null(f.Check());   // Still arriving: nothing may be sent.
        f.Arrived();
        return f;
    }
    private void Save(EditedFile f, string text) { File.WriteAllText(f.LocalPath, text); File.SetLastWriteTimeUtc(f.LocalPath, _time.AddSeconds(++_saves)); }

    [Fact]
    public void Each_file_has_its_own_folder_and_keeps_its_name()
    {
        EditedFile a = _folder.Open("/srv/a.txt", _entry), b = _folder.Open("/other/a.txt", _entry);
        Assert.NotEqual(a.LocalPath, b.LocalPath);
        Assert.Equal("a.txt", Path.GetFileName(a.LocalPath));
        Assert.Equal(new TransferRequest(TransferDirection.Download, a.LocalPath, "/srv/a.txt"), a.Download());
    }

    [Theory]
    [InlineData("/srv/a:b", FileKind.File)]
    [InlineData("/srv/..\\x", FileKind.File)]
    [InlineData("/srv/con", FileKind.File)]
    [InlineData("/srv/folder", FileKind.Directory)]
    [InlineData("/srv/pipe", FileKind.Other)]
    [InlineData("/srv/link", FileKind.Symlink)]
    public void What_cannot_be_edited_is_refused(string path, FileKind kind)
    {
        Assert.Throws<MacScpException>(() => _folder.Open(path, new("x", kind, 0, default)));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public void A_save_is_sent_once_it_is_complete_and_replaces_only_the_file_that_was_opened()
    {
        var f = Opened();
        Assert.Null(f.Check()); Assert.Null(f.Check()); Assert.False(f.HasUnsent);
        Save(f, "two");
        Assert.True(f.HasUnsent);
        Assert.Null(f.Check());
        Save(f, "two and more");   // The editor was still writing.
        Assert.Null(f.Check());
        Assert.Equal(new TransferRequest(TransferDirection.Upload, f.LocalPath, "/srv/a.txt", Replaces: FileStamp.Of(_entry), TargetFolder: "/srv", Like: _entry), f.Check());
        Assert.True(f.IsSending);
        Assert.Null(f.Check());
        var there = new FileStamp(12, DateTimeOffset.UnixEpoch);
        f.Saved(there);
        Assert.Equal((false, false, there), (f.IsSending, f.HasUnsent, f.Server));
        Assert.Null(f.Check());
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void An_editor_that_saves_into_a_new_file_and_swaps_it_in_is_followed(bool atOnce)
    {
        var f = Opened();
        var fresh = f.LocalPath + ".tmp"; File.WriteAllText(fresh, "new text"); File.SetLastWriteTimeUtc(fresh, _time.AddSeconds(9));
        if (atOnce) File.Replace(fresh, f.LocalPath, null);
        else
        {
            File.Delete(f.LocalPath);
            Assert.Null(f.Check()); Assert.Null(f.Check()); Assert.False(f.IsSending);   // Nothing to send while it is gone.
            File.Move(fresh, f.LocalPath);
        }
        Assert.Null(f.Check());
        Assert.NotNull(f.Check());
        f.Saved(new(8, default));
        Assert.False(f.HasUnsent);
    }

    [Fact]
    public void A_save_during_an_upload_is_sent_after_it()
    {
        var f = Opened();
        Save(f, "two"); f.Check(); Assert.NotNull(f.Check());
        Save(f, "three"); Assert.Null(f.Check()); Assert.Null(f.Check());
        f.Saved(null);
        Assert.True(f.HasUnsent);
        var next = f.Check();
        Assert.Equal(-1, next!.Replaces!.Size);   // Nobody knows what is there now, so the usual question comes.
        f.Saved(new(5, default));
        Assert.False(f.HasUnsent);
    }

    [Fact]
    public void A_failed_upload_stays_unsent_and_waits_for_the_next_save_or_the_user()
    {
        var f = Opened();
        Save(f, "two"); f.Check(); Assert.NotNull(f.Check());
        f.NotSaved();
        Assert.True(f.HasUnsent); Assert.False(f.IsSending);
        Assert.Null(f.Check()); Assert.Null(f.Check());
        f.SendAgain();
        Assert.NotNull(f.Check());
        f.NotSaved();
        Save(f, "three"); f.Check();
        Assert.NotNull(f.Check());
    }

    [Fact]
    public void A_save_while_the_upload_waits_is_a_reason_to_try_again_once()
    {
        var f = Opened();
        Save(f, "two"); f.Check(); Assert.NotNull(f.Check());
        Assert.False(f.SavedWhileWaiting());   // It is on its way.
        f.Waits();
        f.Check(); Assert.False(f.SavedWhileWaiting());
        Save(f, "three");
        Assert.False(f.SavedWhileWaiting());   // The editor may still be writing.
        Assert.Null(f.Check()); Assert.True(f.SavedWhileWaiting());
        Assert.Null(f.Check()); Assert.False(f.SavedWhileWaiting());
        Assert.True(f.IsSending);
    }

    [Fact]
    public void Closing_an_opening_that_did_not_finish_leaves_nothing()
    {
        var f = _folder.Open("/srv/a.txt", _entry);
        File.WriteAllText(f.LocalPath + ".x.macscp-part", "half");
        Assert.True(_folder.Close(f));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
        f = Opened();
        File.WriteAllText(f.LocalPath + ".x.macscp-part", "of the editor");   // Not ours: the copy had arrived.
        Assert.True(_folder.Close(f));
        Assert.Single(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_copy_is_marked_as_coming_from_elsewhere_and_keeps_its_time()
    {
        var f = Opened();
        Assert.Contains("ZoneId=3", File.ReadAllText(f.LocalPath + ":Zone.Identifier"));
        Assert.Equal(new FileStamp(3, _time), f.Sent);
    }

    [Fact]
    public void A_failed_upload_that_the_user_started_again_counts_only_for_the_same_content()
    {
        var f = Opened();
        Save(f, "two"); f.Check(); f.Check(); f.NotSaved();
        var there = new FileStamp(3, _time.AddSeconds(_saves));
        f.SavedLater(there with { Size = 4 }); Assert.True(f.HasUnsent);
        f.SavedLater(there with { Modified = there.Modified.AddSeconds(-1) }); Assert.True(f.HasUnsent);
        f.SavedLater(there);
        Assert.Equal((false, there), (f.HasUnsent, f.Server));
    }

    [Fact]
    public void A_copy_that_is_gone_for_a_moment_is_not_sent()
    {
        var f = Opened();
        File.Delete(f.LocalPath);
        Assert.Null(f.Check()); Assert.Null(f.Check()); Assert.True(f.HasUnsent);
        Save(f, "two"); Assert.Null(f.Check()); Assert.NotNull(f.Check());
    }

    [Fact]
    public void Closing_deletes_only_what_the_server_has()
    {
        var f = Opened();
        Save(f, "two");
        Assert.False(_folder.Close(f));
        f.Check(); f.Check();
        Assert.False(_folder.Close(f));   // On its way.
        f.Saved(new(3, default));
        using (File.Open(f.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.False(_folder.Close(f));
        Assert.Equal("two", File.ReadAllText(f.LocalPath));
        Assert.True(_folder.Close(f));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public void Closing_keeps_a_backup_of_the_editor_and_never_touches_another_folder()
    {
        var f = Opened();
        var backup = f.LocalPath + ".bak"; File.WriteAllText(backup, "b");
        Assert.True(_folder.Close(f));
        Assert.False(File.Exists(f.LocalPath)); Assert.True(File.Exists(backup));

        var other = Opened();
        Assert.False(new EditFolder(Path.Combine(_root, "elsewhere")).Close(other));
        Assert.True(File.Exists(other.LocalPath));
    }
}

public sealed class EditorTests
{
    private static string Folder(Environment.SpecialFolder f) => @"C:\" + f;

    [Fact]
    public void Finds_editors_for_one_user_for_all_and_by_registration()
    {
        string code = @"C:\LocalApplicationData\Programs\Microsoft VS Code\Code.exe", npp = @"C:\ProgramFilesX86\Notepad++\notepad++.exe", vs = @"D:\VS\Code.exe", pad = @"C:\System\notepad.exe";
        var there = new[] { code, @"C:\ProgramFiles\Microsoft VS Code\Code.exe", npp, vs, pad };
        Assert.Equal([new("Visual Studio Code", code), new("Notepad++", npp), new("Notepad", pad)], Editors.Find(Folder, there.Contains, _ => null));
        Assert.Equal([new("Visual Studio Code", vs), new("Notepad", pad)], Editors.Find(Folder, new[] { vs, pad }.Contains, p => p == "Code.exe" ? vs : null));
        Assert.Equal([new("Notepad", pad)], Editors.Find(Folder, p => p == pad || !Path.IsPathFullyQualified(p), _ => "relative.exe"));
    }

    [Fact]
    public void This_PC_has_at_least_Notepad() => Assert.Contains(Editors.Find(), e => e.Name == "Notepad" && File.Exists(e.Program));

    [Fact]
    public void The_file_is_one_argument_and_the_shell_is_not_used()
    {
        Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", "1");
        try
        {
            var i = Editors.StartInfo(@"C:\e\e.exe", @"C:\x\a b & ""c.bat");
            Assert.Equal((@"C:\e\e.exe", false, @"C:\e"), (i.FileName, i.UseShellExecute, i.WorkingDirectory));
            Assert.Equal([@"C:\x\a b & ""c.bat"], i.ArgumentList);
            Assert.False(i.Environment.ContainsKey("ELECTRON_RUN_AS_NODE"));
        }
        finally { Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", null); }
    }

    [Theory]
    [InlineData("notepad.exe", @"C:\x\a")]
    [InlineData(@"C:\e\e.bat", @"C:\x\a")]
    [InlineData(@"C:\e\e.exe", "/switch")]
    public void Anything_but_a_program_with_a_full_path_is_refused(string program, string file) => Assert.Throws<MacScpException>(() => Editors.StartInfo(program, file));

    [Fact]
    public void A_program_that_is_gone_is_told()
    {
        var e = Assert.Throws<MacScpException>(() => Editors.Start(@"C:\none\none.exe", @"C:\x\a"));
        Assert.Contains(@"C:\none\none.exe", e.Message);
    }
}
