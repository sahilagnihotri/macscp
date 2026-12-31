using System.Diagnostics;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Tests;

/// <summary>The disposable server that asks for more than a password (shared/test-server/otp-server.sh). Each of its users is asked something else.</summary>
public static class OtpServer
{
    public const string Code = "424242";
    public static readonly string Container = Environment.GetEnvironmentVariable("MACSCP_TEST_OTP_CONTAINER") ?? "macscp-test-otp";
    public static readonly int Port = int.Parse(Environment.GetEnvironmentVariable("MACSCP_TEST_OTP_PORT") ?? "2223");
    public static Authentication Key => new Authentication.KeyFile(TestServer.Key("id_ed25519"));

    public static ConnectionSettings Settings(string user, ILoginPrompter? prompter, Authentication? authentication = null) =>
        new(TestServer.Host, Port, user, authentication ?? new Authentication.Password(TestServer.Password))
        {
            KnownHostsPath = Path.Combine(Path.GetTempPath(), "macscp-none", Guid.NewGuid().ToString("N")), SystemKnownHostsPath = null,
            Prompter = new Prompter(HostKeyDecision.TrustOnce), LoginPrompter = prompter,
        };

    /// <summary>A user of this test alone, whose code is accepted one time. Another test run may use the same server at the same time.</summary>
    /// <param name="single">The server allows them one session for each connection.</param>
    public static string NewUser(bool single = false)
    {
        var user = (single ? "oncesingle" : "once") + Guid.NewGuid().ToString("N")[..12];
        Run(["exec", Container, "sh", "-c", $"exec 9>/run/users.lock; flock 9; adduser -D -s /bin/sh {user} && echo {user}:{TestServer.Password} | chpasswd"]);
        return user;
    }
    /// <summary>Ends their connections and removes them with their files. In the container only.</summary>
    public static void Remove(string user) => Run(["exec", Container, "sh", "-c", $"exec 9>/run/users.lock; flock 9; pkill -KILL -u {user}; rm -f /run/used-{user}; deluser --remove-home {user}"]);
    /// <summary>A code that was used is accepted once more, as if it was a new one.</summary>
    public static void NewCode(string user) => Run(["exec", Container, "rm", "-f", "/run/used-" + user]);
    /// <summary>Ends every connection of the user, on the server.</summary>
    public static void Cut(string user) => Run(["exec", Container, "pkill", "-u", user]);

    /// <summary>Whether the server still has a connection of the user.</summary>
    public static bool IsConnected(string user) => Run(["exec", Container, "sh", "-c", $"pgrep -u {user} || true"]).Trim().Length > 0;

    private static string Run(string[] arguments)
    {
        using var p = Process.Start(new ProcessStartInfo("docker", arguments) { RedirectStandardError = true, RedirectStandardOutput = true })!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"{error} Is the server up? Run: shared/test-server/otp-server.sh ensure");
        return output.Result;
    }
}
