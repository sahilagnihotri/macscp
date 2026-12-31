using System.Diagnostics;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Tests;

/// <summary>Downloads carry the mark a browser gives them, so that Windows checks a program before it runs.</summary>
public sealed class MarkOfTheWebTests(TestServer server) : IClassFixture<TestServer>
{
    private const string Mark = "[ZoneTransfer]\r\nZoneId=3\r\n";
    private readonly string _id = $"{Guid.NewGuid():N}";
    private string Remote => $"{server.Remote}/setup-{_id}";
    private string Local => Path.Combine(server.Local, $"setup-{_id}.exe");

    private void Make(int size) => TestServer.Shell($"head -c {size} /dev/urandom > {Remote}; touch -d '2020-01-02 00:00:00' {Remote}");
    private static string MarkOf(string path) => File.ReadAllText(path + ":Zone.Identifier");

    [Theory]
    [InlineData(0)]
    [InlineData(3_000_000)]
    public async Task A_download_is_marked_before_its_first_byte_and_says_nothing_about_the_server(int size)
    {
        Make(size);
        string? early = null;
        await server.Session.DownloadAsync(Remote, Local, progress: (_, _) => early ??= MarkOf(SftpSession.PartPath(Local, null)));
        Assert.Equal(Mark, early);
        Assert.Equal(Mark, MarkOf(Local));
        Assert.Equal(size, new FileInfo(Local).Length);
        Assert.Equal(new DateTime(2020, 1, 2), File.GetLastWriteTimeUtc(Local));
    }

    [Fact]
    public async Task Windows_itself_sees_the_mark()
    {
        Make(10);
        await server.Session.DownloadAsync(Remote, Local);
        var start = new ProcessStartInfo("powershell.exe") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, Environment = { ["MACSCP_FILE"] = Local } };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", "(Get-Item -LiteralPath $env:MACSCP_FILE -Stream *).Stream; [Security.Policy.Zone]::CreateFromUrl('file:///' + $env:MACSCP_FILE).SecurityZone" }) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var said = await p.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Assert.Equal([":$DATA", "Zone.Identifier", "Internet"], said.Split("\r\n", StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task A_continued_download_and_one_that_replaces_a_file_without_a_mark_are_marked()
    {
        Make(3_000_000);
        await server.Session.DownloadAsync(Remote, Local);
        var whole = File.ReadAllBytes(Local);
        File.Delete(Local + ":Zone.Identifier");
        File.WriteAllBytes(SftpSession.PartPath(Local, null), whole[..1_000_000]);   // Left by a version that did not mark.
        long? first = null;
        await server.Session.DownloadAsync(Remote, Local, resume: true, overwrite: true, progress: (at, _) => first ??= at);
        Assert.Equal(1_000_000, first);
        Assert.Equal(Mark, MarkOf(Local));
        Assert.Equal(whole, File.ReadAllBytes(Local));
    }

    /// <summary>As on a disk that has no place for it. The download counts, not the mark.</summary>
    [Fact]
    public async Task A_mark_that_cannot_be_written_does_not_stop_the_download()
    {
        Make(2_000_000);
        var part = SftpSession.PartPath(Local, null);
        File.WriteAllText(part, "");
        using (new FileStream(part + ":Zone.Identifier", FileMode.Create, FileAccess.Write, FileShare.Delete))
            await server.Session.DownloadAsync(Remote, Local, resume: true);
        Assert.Equal(2_000_000, new FileInfo(Local).Length);
        Assert.Equal("", MarkOf(Local));
    }
}
