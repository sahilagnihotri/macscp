using MacSCP.Core.Files;

namespace MacSCP.Core.Tests;

public class PathRuleTests
{
    [Theory]
    [InlineData("/home/u/work/x", true)]
    [InlineData("/home/other", true)]
    [InlineData("/home/user2", true)]
    [InlineData("/home/u/x/", true)]
    [InlineData("/", false)]
    [InlineData("", false)]
    [InlineData("//", false)]
    [InlineData("/home", false)]
    [InlineData("/tmp", false)]
    [InlineData("/home/u", false)]
    [InlineData("/home/u/", false)]
    [InlineData("home/u/x", false)]
    [InlineData("/home/u/../u", false)]
    [InlineData("/home//u/x", false)]
    [InlineData("/home/u/.", false)]
    [InlineData("/home/u/x\0", false)]
    public void Remote_delete_guard(string path, bool allowed) => Assert.Equal(allowed, PosixPath.IsDeletable(path, "/home/u"));

    [Fact] public void Remote_delete_guard_protects_parents_of_a_deep_home() => Assert.False(PosixPath.IsDeletable("/srv/users", "/srv/users/u/"));

    [Theory]
    [InlineData("/a", true)] [InlineData("/a/", true)]
    [InlineData("/", false)] [InlineData("", false)] [InlineData("a", false)] [InlineData("/a/b", false)] [InlineData("//a", false)] [InlineData("/a//", false)]
    [InlineData("/..", false)] [InlineData("/.", false)] [InlineData("/a\0", false)]
    public void A_folder_directly_below_the_root(string path, bool expected) => Assert.Equal(expected, PosixPath.IsDirectlyBelowRoot(path));

    [Theory]
    [InlineData("/", "", true)] [InlineData("/", "data a www .ssh", true)]
    [InlineData("/home/u", "data", false)] [InlineData("", "data", false)]
    [InlineData("/", "data etc", false)] [InlineData("/", "usr", false)] [InlineData("/", "bin", false)] [InlineData("/", "var", false)] [InlineData("/", "proc", false)] [InlineData("/", "ETC", false)]
    [InlineData("/", "C", false)] [InlineData("/", "d:", false)]
    public void Only_a_root_without_folders_of_a_system_is_the_users_own(string home, string names, bool own) =>
        Assert.Equal(own, PosixPath.IsRootOfUser(home, names.Split(' ', StringSplitOptions.RemoveEmptyEntries)));

    // Pure text checks: nothing here is ever handed to a remover.
    [Theory]
    [InlineData(@"D:\work\x", true)]
    [InlineData(@"C:\Users\me\work", true)]
    [InlineData(@"C:\Users\me\work\", true)]
    [InlineData(@"C:\Users\me2", true)]
    [InlineData(@"\\server\share\a\b", true)]
    [InlineData(@"\\server\share\a", false)]
    [InlineData(@"\\server\share", false)]
    [InlineData("", false)]
    [InlineData(@"C:\", false)]
    [InlineData(@"C:", false)]
    [InlineData(@"C:x\y", false)]
    [InlineData(@"\x\y", false)]
    [InlineData(@"C:\Users", false)]
    [InlineData(@"C:\Users\me", false)]
    [InlineData(@"c:\users\ME\", false)]
    [InlineData(@"C:\Users\me\x\..", false)]
    [InlineData(@"C:\Users\me\.", false)]
    [InlineData(@"C:\Users\me\\x", false)]
    [InlineData(@"C:\Users\me.", false)]
    [InlineData(@"C:/Users/me/x", false)]
    [InlineData(@"\\?\C:\Users\me", false)]
    [InlineData(@"\\.\C:\a\b", false)]
    [InlineData(@"C:\Windows\System32", false)]
    [InlineData(@"work\x\y", false)]
    public void Local_delete_guard(string path, bool allowed) => Assert.Equal(allowed, LocalSource.IsDeletable(path, @"C:\Users\me"));

    [Fact]
    public void Local_delete_guard_protects_this_users_own_folders()
    {
        foreach (var f in new[] { Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.LocalApplicationData })
            Assert.False(LocalSource.IsDeletable(Environment.GetFolderPath(f), @"C:\Users\me"), f.ToString());
    }

    [Theory]
    [InlineData(@"D:\old", true)] [InlineData(@"D:\old\", true)] [InlineData(@"c:\old", true)]
    [InlineData(@"D:\", false)] [InlineData("D:", false)] [InlineData(@"D:\a\b", false)] [InlineData(@"D:\a\..", false)] [InlineData(@"D:\old.", false)] [InlineData("D:/old", false)] [InlineData(@"D:old", false)]
    [InlineData(@"\\server\share\old", false)] [InlineData(@"\\?\D:\old", false)] [InlineData(@"E:\me", false)] [InlineData(@"E:\", false)] [InlineData(@"C:\Users", false)] [InlineData(@"C:\Windows", false)]
    public void A_folder_at_the_top_of_a_drive(string path, bool expected) => Assert.Equal(expected, LocalSource.IsTopFolder(path, path[0] == 'E' ? @"E:\me\home" : @"C:\Users\me"));

    [Theory]
    [InlineData(@"D:\old", FileAttributes.Directory, DriveType.Fixed, @"\\?\D:\old", true)]
    [InlineData(@"d:\old\", FileAttributes.Directory | FileAttributes.Hidden, DriveType.Fixed, @"\\?\D:\Old", true)]
    [InlineData(@"D:\old", FileAttributes.Directory | FileAttributes.System, DriveType.Fixed, @"\\?\D:\old", false)]
    [InlineData(@"D:\old", (FileAttributes)(-1), DriveType.Fixed, @"\\?\D:\old", false)]
    [InlineData(@"D:\old", FileAttributes.Directory, DriveType.Removable, @"\\?\D:\old", false)]
    [InlineData(@"D:\old", FileAttributes.Directory, DriveType.Network, @"\\?\D:\old", false)]
    [InlineData(@"D:\me", FileAttributes.Directory, DriveType.Fixed, @"\\?\C:\Users\me", false)]   // A drive made with "subst".
    [InlineData(@"c:\old", FileAttributes.Directory, DriveType.Fixed, @"\\?\C:\old", false)]
    public void A_folder_at_the_top_of_a_drive_goes_only_where_nothing_of_windows_is(string path, FileAttributes attributes, DriveType drive, string real, bool allowed) =>
        Assert.Equal(allowed, LocalSource.IsTopFolderDeletable(path, new(attributes, drive, real), @"C:\Windows\system32"));

    [Theory]
    [InlineData("/", "/", "/")]
    [InlineData("/a", "/", "a")]
    [InlineData("/a/b", "/a", "b")]
    [InlineData("/a/b/", "/a", "b")]
    [InlineData("a", ".", "a")]
    public void Posix_parts(string path, string parent, string last)
    {
        Assert.Equal(parent, PosixPath.Parent(path));
        Assert.Equal(last, PosixPath.LastComponent(path));
    }

    [Fact]
    public void Posix_join() => Assert.Equal(["/a", "/a/b", "/a/b", "b"], [PosixPath.Join("/", "a"), PosixPath.Join("/a", "b"), PosixPath.Join("/a/", "b"), PosixPath.Join("", "b")]);

    [Theory]
    [InlineData("a", true)] [InlineData("...", true)] [InlineData(@"a\b", true)]
    [InlineData("", false)] [InlineData(".", false)] [InlineData("..", false)] [InlineData("a/b", false)] [InlineData("a\nb", false)] [InlineData("a\0", false)]
    public void Safe_names(string name, bool safe) => Assert.Equal(safe, PosixPath.IsSafeName(name));

    [Theory]
    [InlineData("report.pdf")] [InlineData("å ü")] [InlineData(".bashrc")] [InlineData("console")] [InlineData("COM10")] [InlineData("aux1.c")]
    public void Names_windows_can_hold(string name) => Assert.Null(WindowsNames.Problem(name));

    [Theory]
    [InlineData("")] [InlineData(".")] [InlineData("..")] [InlineData("a:b")] [InlineData(@"a\b")] [InlineData("a/b")] [InlineData("a*")] [InlineData("a?")] [InlineData("a\"")]
    [InlineData("<")] [InlineData(">")] [InlineData("|")] [InlineData("a\tb")] [InlineData("a.")] [InlineData("a ")] [InlineData("con")] [InlineData("NUL.txt")]
    [InlineData("com1.a.b")] [InlineData("LPT¹")] [InlineData("aux .c")] [InlineData("CONOUT$")]
    public void Names_windows_cannot_hold(string name) => Assert.NotNull(WindowsNames.Problem(name));

    [Fact]
    public void Names_may_be_as_long_as_ntfs_allows()
    {
        Assert.Null(WindowsNames.Problem(new string('a', WindowsNames.MaxLength)));
        Assert.NotNull(WindowsNames.Problem(new string('a', WindowsNames.MaxLength + 1)));
        Assert.Equal(255, WindowsNames.MaxLength);
    }

    [Theory]
    [InlineData("/d/", "a", 255)] [InlineData("/d/", "\u6F22", 255)] [InlineData(@"C:\d\", "\U0001F600", 255)]
    public void The_part_name_of_a_long_name_fits_and_stays_whole(string folder, string letter, int limit)
    {
        var part = Sftp.SftpSession.PartPath(folder + string.Concat(Enumerable.Repeat(letter, 300 / letter.Length)), "0123456789abcdef");
        Assert.StartsWith(folder + letter, part);
        Assert.EndsWith(".0123456789abcdef" + Sftp.SftpSession.PartSuffix, part);
        int bytes = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetByteCount(part[folder.Length..]);   // Throws for half a letter.
        Assert.InRange(bytes, limit - 3, limit);
        Assert.Equal("/a/b.0123456789abcdef" + Sftp.SftpSession.PartSuffix, Sftp.SftpSession.PartPath("/a/b", "0123456789abcdef"));
    }
}
