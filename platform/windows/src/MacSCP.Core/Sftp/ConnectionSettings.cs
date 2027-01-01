namespace MacSCP.Core.Sftp;

public abstract record Authentication
{
    public sealed record Password(string Value) : Authentication { public override string ToString() => "Password"; }
    public sealed record KeyFile(string Path, string? Passphrase = null) : Authentication { public override string ToString() => $"KeyFile {Path}"; }
    public sealed record Agent : Authentication;
}

public enum HostKeyDecision { Reject, TrustOnce, TrustAndSave }

/// <param name="Fingerprint">"SHA256:" and unpadded base64, the way ssh prints it.</param>
public sealed record HostKeyInfo(string Host, int Port, string KeyType, string Fingerprint);

/// <summary>Asked only for a server that has never been seen. A changed key is refused without asking.</summary>
public interface IHostKeyPrompter
{
    Task<HostKeyDecision> DecideAsync(HostKeyInfo info, CancellationToken ct);
}

public sealed record ConnectionSettings(string Host, int Port, string Username, Authentication Authentication)
{
    public string KnownHostsPath { get; init; } = KnownHosts.DefaultPath;
    /// <summary>Read, never written.</summary>
    public string? SystemKnownHostsPath { get; init; } = KnownHosts.SystemPath;
    public IHostKeyPrompter? Prompter { get; init; }
    /// <summary>Without it a server that wants more than a password or a key refuses the login.</summary>
    public ILoginPrompter? LoginPrompter { get; init; }
    /// <summary>
    /// Gets what the server says during a login without asking anything, such as the address of a page where the user has to log in. Cleaned for a window, but still
    /// written by the server. Called on any thread. The answer tells whether the user can see it: only then may the login take longer.
    /// </summary>
    public Func<string, bool>? ServerSays { get; init; }
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>How long one request may go unanswered.</summary>
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(30);
}
