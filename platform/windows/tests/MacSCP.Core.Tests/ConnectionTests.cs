using System.Net;
using System.Net.Sockets;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Tests;

public sealed class ConnectionTests(TestServer server) : IClassFixture<TestServer>, IDisposable
{
    private readonly string _known = Path.Combine(server.Local, Guid.NewGuid().ToString("N"));
    public void Dispose() => File.Delete(_known);

    private ConnectionSettings Settings(Authentication? a = null, IHostKeyPrompter? p = null) => server.Settings(a, p) with { KnownHostsPath = _known };

    private static async Task ConnectAsync(ConnectionSettings settings)
    {
        await using var s = new SftpSession(settings);
        await s.ConnectAsync(TestContext.Current.CancellationToken);
        Assert.Equal("/home/tester", await s.RealPathAsync("."));
    }

    private static string ServerKey(string type) => string.Join(' ', TestServer.Shell($"cat /etc/ssh/ssh_host_{type}_key.pub").Split(' ')[..2]);
    private static string Name => $"[{TestServer.Host}]:{TestServer.Port}";

    [Fact] public Task Password() => ConnectAsync(Settings());
    [Fact] public Task Key() => ConnectAsync(Settings(new Authentication.KeyFile(TestServer.Key("id_ed25519"))));
    [Fact] public Task Key_with_passphrase() => ConnectAsync(Settings(new Authentication.KeyFile(TestServer.Key("id_ed25519_pass"), TestServer.Passphrase)));

    [Fact]
    public async Task Refused_credentials()
    {
        await Expect.Error(ErrorKind.AuthenticationFailed, () => ConnectAsync(Settings(new Authentication.Password("wrong"))));
        var wrong = await Expect.Error(ErrorKind.AuthenticationFailed, () => ConnectAsync(Settings(new Authentication.KeyFile(TestServer.Key("id_ed25519_pass"), "wrong"))));
        Assert.Contains("passphrase is wrong", wrong.Message);
        var missing = await Expect.Error(ErrorKind.AuthenticationFailed, () => ConnectAsync(Settings(new Authentication.KeyFile(TestServer.Key("id_ed25519_pass")))));
        Assert.Contains("needs a passphrase", missing.Message);
    }

    [Fact]
    public async Task Unusable_key_files_explain_themselves()
    {
        await Expect.Error(ErrorKind.Local, () => ConnectAsync(Settings(new Authentication.KeyFile(Path.Combine(server.Local, "none")))));
        var ppk = server.LocalFile("x.ppk", "PuTTY-User-Key-File-3: ssh-ed25519\n"u8.ToArray());
        Assert.Contains("PuTTYgen", (await Expect.Error(ErrorKind.Local, () => ConnectAsync(Settings(new Authentication.KeyFile(ppk))))).Message);
    }

    [Fact]
    public async Task Nobody_listening()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start(); int port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        await Expect.Error(ErrorKind.ConnectionFailed, () => ConnectAsync(Settings() with { Port = port }));
    }

    [Fact]
    public async Task A_silent_server_times_out_and_cancel_works()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var settings = Settings() with { Port = ((IPEndPoint)silent.LocalEndpoint).Port, ConnectTimeout = TimeSpan.FromSeconds(1) };
        await Expect.Error(ErrorKind.ConnectionFailed, () => ConnectAsync(settings));
        using var cancel = new CancellationTokenSource(200);
        await using var s = new SftpSession(settings with { ConnectTimeout = TimeSpan.FromSeconds(30) });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.ConnectAsync(cancel.Token));
    }

    [Fact]
    public async Task Unknown_host_asks_and_trust_and_save_is_remembered()
    {
        var p = new Prompter(HostKeyDecision.TrustAndSave);
        await ConnectAsync(Settings(p: p));
        await ConnectAsync(Settings(p: p));
        var asked = Assert.Single(p.Asked);
        var expected = TestServer.Shell($"ssh-keygen -lf /etc/ssh/ssh_host_{asked.KeyType.Replace("ssh-", "").Replace("ecdsa-sha2-nistp256", "ecdsa")}_key.pub");
        Assert.Contains($" {asked.Fingerprint} ", expected);
        Assert.StartsWith(Name + " ", File.ReadAllText(_known));
    }

    [Fact]
    public async Task Trust_once_saves_nothing()
    {
        await ConnectAsync(Settings(p: new Prompter(HostKeyDecision.TrustOnce)));
        Assert.False(File.Exists(_known));
    }

    [Fact]
    public async Task Rejected_or_nobody_to_ask()
    {
        await Expect.Error(ErrorKind.HostKeyRejected, () => ConnectAsync(Settings(p: new Prompter(HostKeyDecision.Reject))));
        await Expect.Error(ErrorKind.HostKeyRejected, () => ConnectAsync(Settings() with { Prompter = null }));
        Assert.False(File.Exists(_known));
    }

    // A different valid key: this client's own public key is certainly not the server's.
    [Theory]
    [InlineData("{0} {1}")]
    [InlineData("[127.*]:* {1}")]
    [InlineData("{0} ssh-ed25519 broken")]
    public async Task Changed_key_is_refused_without_asking(string line)
    {
        var other = string.Join(' ', File.ReadAllText(TestServer.Key("id_ed25519.pub")).Split(' ')[..2]);
        File.WriteAllText(_known, string.Format(line, Name, other) + "\n");
        var p = new Prompter(HostKeyDecision.TrustAndSave);
        await Expect.Error(ErrorKind.HostKeyChanged, () => ConnectAsync(Settings(p: p)));
        Assert.Empty(p.Asked);
    }

    [Fact]
    public async Task Unreadable_known_hosts_stops_the_connection()
    {
        File.WriteAllText(_known, "");
        using var locked = new FileStream(_known, FileMode.Open, FileAccess.Read, FileShare.None);
        var p = new Prompter(HostKeyDecision.TrustAndSave);
        await Expect.Error(ErrorKind.Local, () => ConnectAsync(Settings(p: p)));
        Assert.Empty(p.Asked);
    }

    // With only the ecdsa or rsa key on record, the server's other keys must not look like an attack.
    [Theory]
    [InlineData("ecdsa")]
    [InlineData("rsa")]
    [InlineData("ed25519")]
    public async Task Any_recorded_key_type_is_enough(string type)
    {
        File.WriteAllText(_known, $"{Name} {ServerKey(type)}\n");
        await ConnectAsync(Settings() with { Prompter = null });
    }

    [Fact]
    public async Task Use_before_connect_and_after_dispose()
    {
        var s = new SftpSession(Settings());
        await Expect.Error(ErrorKind.NotConnected, () => s.ListAsync("/"));
        await s.ConnectAsync();
        await Expect.Error(ErrorKind.AlreadyConnected, () => s.ConnectAsync());
        await s.DisposeAsync();
        Assert.False(s.IsConnected);
        await Expect.Error(ErrorKind.NotConnected, () => s.ListAsync("/"));
    }

    [Fact]
    public void Secrets_do_not_appear_in_text()
    {
        Assert.DoesNotContain("hunter2", Settings(new Authentication.Password("hunter2")).ToString());
        Assert.DoesNotContain("hunter2", Settings(new Authentication.KeyFile("k", "hunter2")).ToString());
    }
}
