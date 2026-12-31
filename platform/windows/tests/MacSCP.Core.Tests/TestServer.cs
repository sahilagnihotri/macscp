using System.Diagnostics;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Tests;

/// <summary>
/// The disposable OpenSSH container (shared/test-server). A missing server makes tests fail, never skip.
/// Each instance owns one remote folder and one local temporary folder and removes both.
/// </summary>
public sealed class TestServer : IAsyncLifetime
{
    public const string Host = "127.0.0.1", User = "tester", Password = "testpass", Passphrase = "testphrase", Container = "macscp-test-sftp";
    public static readonly int Port = int.Parse(Environment.GetEnvironmentVariable("MACSCP_TEST_PORT") ?? "2222");

    public string Local { get; } = Directory.CreateTempSubdirectory("macscp-test-").FullName;
    public string Remote { get; } = "/home/tester/data/w-" + Guid.NewGuid().ToString("N");
    public SftpSession Session { get; private set; } = null!;

    public static string Key(string name)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var keys = Path.Combine(d.FullName, "shared", "test-server", ".keys", name);
            if (File.Exists(keys)) return keys;
        }
        throw new InvalidOperationException("No test keys. Run: shared/test-server/sftp-server.sh start");
    }

    public string KnownHosts => Path.Combine(Local, "ssh", "known_hosts");

    public ConnectionSettings Settings(Authentication? authentication = null, IHostKeyPrompter? prompter = null, string user = User) =>
        new(Host, Port, user, authentication ?? new Authentication.Password(Password))
        {
            KnownHostsPath = KnownHosts, SystemKnownHostsPath = null, Prompter = prompter ?? new Prompter(HostKeyDecision.TrustOnce),
        };

    /// <summary>Root of the container. Only root can give a file to someone else.</summary>
    public async Task<SftpSession> ConnectAsRootAsync()
    {
        var s = new SftpSession(Settings(new Authentication.KeyFile(Key("id_ed25519")), user: "root"));
        await s.ConnectAsync();
        return s;
    }

    public async Task<SftpSession> ConnectAsync()
    {
        var s = new SftpSession(Settings());
        await s.ConnectAsync();
        return s;
    }

    public async ValueTask InitializeAsync()
    {
        Session = await ConnectAsync();
        await Session.MakeDirectoryAsync(Remote);
    }

    public async ValueTask DisposeAsync()
    {
        // Through the container, so a bug in our own delete cannot hide here. The path is always ours.
        Shell($"rm -rf {Remote}");
        await Session.DisposeAsync();
        Directory.Delete(Local, true);
    }

    /// <summary>Runs a command inside the container, never on this PC.</summary>
    public static string Shell(string command, string user = "tester")
    {
        var info = new ProcessStartInfo("docker", ["exec", "-u", user, Container, "sh", "-c", command]) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(info)!;
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 ? output.TrimEnd('\n') : throw new InvalidOperationException(command + ": " + error.Result);
    }

    public string LocalFile(string name, byte[] content)
    {
        var path = Path.Combine(Local, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    public static byte[] Bytes(int count, int seed = 1) { var b = new byte[count]; new Random(seed).NextBytes(b); return b; }
}

public sealed class Prompter(HostKeyDecision decision) : IHostKeyPrompter
{
    public List<HostKeyInfo> Asked { get; } = [];
    public Task<HostKeyDecision> DecideAsync(HostKeyInfo info, CancellationToken ct) { Asked.Add(info); return Task.FromResult(decision); }
}

public static class Expect
{
    public static async Task<MacScpException> Error(ErrorKind kind, Func<Task> action)
    {
        var e = await Assert.ThrowsAsync<MacScpException>(action);
        Assert.True(kind == e.Kind, $"expected {kind}, got {e.Kind}: {e.Message}");
        return e;
    }
}

internal static class Junction
{
    /// <summary>Links to folders need no special rights as a junction, unlike symbolic links.</summary>
    public static void Create(string link, string target)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { RedirectStandardOutput = true })!;
        p.StandardOutput.ReadToEnd(); p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }
}
