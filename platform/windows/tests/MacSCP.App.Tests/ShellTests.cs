using System.Security.Principal;
using System.Text;
using MacSCP.App.Models;
using MacSCP.App.Shell;

namespace MacSCP.App.Tests;

public sealed class ShellTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("macscp-app-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    /// <summary>The two files Windows keeps for one deleted path: $I says where it was, $R is the content.</summary>
    private static (string Info, string Content)? InBin(string path)
    {
        var bin = Path.Combine(Path.GetPathRoot(path)!, "$Recycle.Bin", WindowsIdentity.GetCurrent().User!.Value);
        foreach (var info in Directory.EnumerateFiles(bin, "$I*"))
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(info); } catch (IOException) { continue; }
            if (bytes.Length > 28 && Encoding.Unicode.GetString(bytes, 28, bytes.Length - 28).TrimEnd('\0') == path) return (info, Path.Combine(bin, "$R" + Path.GetFileName(info)[2..]));
        }
        return null;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Deleting_goes_to_the_recycle_bin(bool folder)
    {
        // The name is random and in our own temporary folder. Only its two entries are taken out of the bin again.
        var path = Path.Combine(_root, "recycled-" + Guid.NewGuid().ToString("N"));
        var neighbour = path + "x";
        File.WriteAllText(neighbour, "stays");
        if (folder) { Directory.CreateDirectory(path); File.WriteAllText(Path.Combine(path, "in"), "content"); } else File.WriteAllText(path, "content");
        if (folder) new RecycleBin().RemoveTree(path); else new RecycleBin().RemoveFile(path);
        Assert.False(Path.Exists(path));
        Assert.True(File.Exists(neighbour));
        var kept = InBin(path);
        Assert.NotNull(kept);
        var (info, content) = kept.Value;
        Assert.Equal("content", File.ReadAllText(folder ? Path.Combine(content, "in") : content));
        File.Delete(info);
        if (folder) { File.Delete(Path.Combine(content, "in")); Directory.Delete(content); } else File.Delete(content);
    }

    [Fact]
    public void Refuses_wildcards_and_relative_paths()
    {
        File.WriteAllText(Path.Combine(_root, "a"), ""); File.WriteAllText(Path.Combine(_root, "b"), "");
        foreach (var bad in new[] { Path.Combine(_root, "*"), Path.Combine(_root, "?"), "a", _root + "\\a\0" + _root + "\\b" })
            Assert.Throws<IOException>(() => new RecycleBin().RemoveFile(bad));
        Assert.Throws<IOException>(() => new RecycleBin().RemoveFile(Path.Combine(_root, "none")));
        Assert.Equal(2, Directory.GetFiles(_root).Length);
    }

    [Fact]
    public void Remembers_the_window_and_survives_a_damaged_file()
    {
        var profile = new Profile(_root);
        Assert.True(profile.LoadState().ShowHidden);
        profile.SaveState(new() { Left = 5, Width = 900, ShowHidden = false, LocalFolder = @"C:\x" });
        Assert.Equal((5d, 900d, false, @"C:\x"), (new Profile(_root).LoadState() is var s ? (s.Left, s.Width, s.ShowHidden, s.LocalFolder) : default));
        Assert.True(double.IsNaN(s.Top));
        File.WriteAllText(Path.Combine(_root, "state.json"), "{");
        Assert.Equal(1180, profile.LoadState().Width);
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(999, "999 B")]
    [InlineData(1000, "0.98 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(10_240, "10.0 KB")]
    [InlineData(123_456_789, "118 MB")]
    [InlineData(1e18, "888 PB")]
    public void Sizes(double bytes, string text) => Assert.Equal(text, Format.Size(bytes).Replace(',', '.'));

    [Theory]
    [InlineData("0755", "rwxr-xr-x")]
    [InlineData("4755", "rwsr-xr-x")]
    [InlineData("2644", "rw-r-Sr--")]
    [InlineData("1777", "rwxrwxrwt")]
    [InlineData("1000", "--------T")]
    public void Rights(string octal, string text) => Assert.Equal(text, Format.Rights(Convert.ToInt32(octal, 8)));
}
