using System.Security.Cryptography;
using System.Text;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Tests;

public sealed class KnownHostsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("macscp-kh-").FullName;
    private string File1 => Path.Combine(_dir, "known_hosts");
    public void Dispose() => Directory.Delete(_dir, true);

    private HostKeyStatus Check(string content, string host = "example.org", int port = 22)
    {
        File.WriteAllText(File1, content);
        return KnownHosts.Check([File1], host, port, "ssh-ed25519", "AAAAgood");
    }

    [Theory]
    [InlineData("example.org ssh-ed25519 AAAAgood", HostKeyStatus.Trusted)]
    [InlineData("EXAMPLE.org ssh-ed25519 AAAAgood comment here", HostKeyStatus.Trusted)]
    [InlineData("other,example.org\tssh-ed25519\tAAAAgood", HostKeyStatus.Trusted)]
    [InlineData("example.org ssh-ed25519 AAAAbad", HostKeyStatus.Changed)]
    [InlineData("example.org ssh-rsa AAAAgood", HostKeyStatus.Changed)]
    [InlineData("example.org", HostKeyStatus.Changed)]
    [InlineData("*.org ssh-ed25519 AAAAbad", HostKeyStatus.Changed)]
    [InlineData("*.org ssh-ed25519 AAAAgood", HostKeyStatus.Trusted)]
    [InlineData("*.org,!example.org ssh-ed25519 AAAAbad", HostKeyStatus.Unknown)]
    [InlineData("example.org ssh-ed25519 AAAAbad\nexample.org ssh-ed25519 AAAAgood", HostKeyStatus.Trusted)]
    [InlineData("@revoked * ssh-ed25519 AAAAgood\nexample.org ssh-ed25519 AAAAgood", HostKeyStatus.Revoked)]
    [InlineData("@revoked example.org ssh-ed25519 AAAAbad", HostKeyStatus.Unknown)]
    [InlineData("@cert-authority *.org ssh-ed25519 AAAAgood", HostKeyStatus.Changed)]
    [InlineData("# example.org ssh-ed25519 AAAAgood", HostKeyStatus.Unknown)]
    [InlineData("[example.org]:2222 ssh-ed25519 AAAAgood", HostKeyStatus.Unknown)]
    [InlineData("example.org.evil ssh-ed25519 AAAAgood", HostKeyStatus.Unknown)]
    [InlineData("|1|not base64|x ssh-ed25519 AAAAgood", HostKeyStatus.Unknown)]
    [InlineData("", HostKeyStatus.Unknown)]
    public void Lines(string content, HostKeyStatus expected) => Assert.Equal(expected, Check(content));

    [Fact]
    public void Another_port_is_another_host()
    {
        Assert.Equal(HostKeyStatus.Trusted, Check("[example.org]:2222 ssh-ed25519 AAAAgood", port: 2222));
        Assert.Equal(HostKeyStatus.Unknown, Check("example.org ssh-ed25519 AAAAgood", port: 2222));
    }

    [Fact]
    public void Hashed_names()
    {
        var salt = RandomNumberGenerator.GetBytes(20);
        string Line(string key) => $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes("example.org")))} ssh-ed25519 {key}";
        Assert.Equal(HostKeyStatus.Trusted, Check(Line("AAAAgood")));
        Assert.Equal(HostKeyStatus.Changed, Check(Line("AAAAbad")));
        Assert.Equal(HostKeyStatus.Unknown, Check(Line("AAAAbad"), host: "other.org"));
    }

    [Fact]
    public void Missing_files_mean_unknown_but_an_unreadable_file_is_an_error()
    {
        Assert.Equal(HostKeyStatus.Unknown, KnownHosts.Check([File1, Path.Combine(_dir, "no", "file")], "h", 22, "t", "k"));
        File.WriteAllText(File1, "");
        using var locked = new FileStream(File1, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Equal(ErrorKind.Local, Assert.Throws<MacScpException>(() => KnownHosts.Check([File1], "h", 22, "t", "k")).Kind);
    }

    [Fact]
    public void Add_creates_the_file_and_keeps_existing_lines_intact()
    {
        var file = Path.Combine(_dir, "new", "known_hosts");
        KnownHosts.Add(file, "Example.org", 22, "ssh-ed25519", "AAAA1");
        File.AppendAllText(file, "# no line break at the end");
        KnownHosts.Add(file, "example.org", 2222, "ssh-ed25519", "AAAA2");
        Assert.Equal("example.org ssh-ed25519 AAAA1\n# no line break at the end\n[example.org]:2222 ssh-ed25519 AAAA2\n", File.ReadAllText(file));
    }
}
