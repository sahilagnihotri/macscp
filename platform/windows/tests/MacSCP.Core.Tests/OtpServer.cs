using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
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
    /// <summary>A user with the real Google Authenticator, set up by its own program with a secret of this test. Each code counts one time, and only three tries are allowed in 30 seconds.</summary>
    /// <param name="withKey">They log in with the key and a code instead of the password and a code.</param>
    public static string NewGoogleUser(bool withKey = false)
    {
        var user = (withKey ? "keygoogle" : "google") + Guid.NewGuid().ToString("N")[..12];
        Run(["exec", Container, "sh", "-c", $"exec 9>/run/users.lock; flock 9; adduser -D -s /bin/sh {user} && echo {user}:{TestServer.Password} | chpasswd && su {user} -c 'google-authenticator -t -d -f -C -q -r 3 -R 30 -w 3 -e 1'"]);
        return user;
    }
    /// <summary>What the app on a phone would show now, by the clock of the server, and the code for the case that the phone is lost.</summary>
    public static (string Code, string Emergency) GoogleCodes(string user)
    {
        var lines = Run(["exec", Container, "sh", "-c", $"date +%s; cat /home/{user}/.google_authenticator"]).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // RFC 6238: the secret is base 32, and the code comes from the number of half minutes since 1970.
        var bits = string.Concat(lines[1].Trim().Select(c => Convert.ToString("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c), 2).PadLeft(5, '0')));
        byte[] secret = [.. Enumerable.Range(0, bits.Length / 8).Select(i => Convert.ToByte(bits.Substring(i * 8, 8), 2))], time = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(time, long.Parse(lines[0]) / 30);
        var hash = HMACSHA1.HashData(secret, time);
        var number = BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(hash[^1] & 15)) & int.MaxValue;
        return ((number % 1_000_000).ToString("D6"), lines[^1].Trim());
    }
    /// <summary>Ends their connections and removes them with their files. In the container only.</summary>
    public static void Remove(string user) => Run(["exec", Container, "sh", "-c", $"exec 9>/run/users.lock; flock 9; pkill -KILL -u {user}; rm -f /run/used-{user}; deluser --remove-home {user}"]);
    /// <summary>A user who sees one folder as "/", logs in with the key and is asked nothing. OpenSSH wants that folder to be root's, so only a user with the number of root can change what is directly in it.</summary>
    /// <param name="content">Commands that fill the folder. They run in it.</param>
    public static string NewJail(string content, bool root = true)
    {
        var user = "jail" + Guid.NewGuid().ToString("N")[..12];
        var id = root ? "0:0" : "65534:65534";
        Run(["exec", Container, "sh", "-c", $"exec 9>/run/users.lock; flock 9; mkdir -p /srv/{user} && cd /srv/{user} && {content} && echo '{user}:x:{id}::/:/bin/sh' >> /etc/passwd"]);
        return user;
    }
    /// <summary>In the container only.</summary>
    public static void RemoveJail(string user) => Run(["exec", Container, "sh", "-c", $"exec 9>/run/users.lock; flock 9; sed -i '/^{user}:/d' /etc/passwd; rm -rf /srv/{user}"]);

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
