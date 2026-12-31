using MacSCP.Core.Files;
using Tmds.Ssh;

namespace MacSCP.Core.Sftp;

/// <summary>One authenticated SFTP connection. All use of the SSH library is behind this class.</summary>
public sealed partial class SftpSession(ConnectionSettings settings) : IAsyncDisposable
{
    public const string PartSuffix = ".macscp-part";
    /// <summary>Where a transfer to <paramref name="destination"/> collects its bytes.</summary>
    public static string PartPath(string destination, string? partId = null)
    {
        if (partId is null) return destination + PartSuffix;
        var suffix = "." + partId + PartSuffix;
        // File systems allow 255 bytes or characters. The id alone tells two part files apart, so a long name can lose its end.
        int start = destination.LastIndexOf(destination.StartsWith('/') ? '/' : '\\') + 1, bytes = suffix.Length, end = start;
        foreach (var rune in destination.AsSpan(start).EnumerateRunes())
        {
            if ((bytes += rune.Utf8SequenceLength) > 255) break;
            end += rune.Utf16SequenceLength;
        }
        return destination[..end] + suffix;
    }

    private SftpClient? _client;
    private string? _acceptedKey;
    private MacScpException? _hostKeyError;

    public ConnectionSettings Settings { get; } = settings;
    public bool IsConnected => _client is not null;

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (_client is not null) throw new MacScpException(ErrorKind.AlreadyConnected, "Already connected");
        _hostKeyError = null;
        var known = KnownHostsFiles();
        var client = new SftpClient(new SshClientSettings
        {
            HostName = Settings.Host,
            Port = Settings.Port,
            UserName = Settings.Username,
            Credentials = Credentials(Settings.Authentication),
            ConnectTimeout = Settings.ConnectTimeout,
            KeepAliveInterval = TimeSpan.FromSeconds(10),
            KeepAliveCountMax = 3,
            AutoReconnect = false,
            UserKnownHostsFilePaths = [known[0]],
            GlobalKnownHostsFilePaths = [.. known.Skip(1)],
            UpdateKnownHostsFileAfterAuthentication = false,
            HostAuthentication = CheckHostKeyAsync,
            SetNonInteractiveWhenConsoleIsRedirected = false,
            BannerHandler = null,
        });
        try
        {
            await client.ConnectAsync(ct).ConfigureAwait(false);
            _client = client;
        }
        catch (Exception e)
        {
            client.Dispose();
            if (_hostKeyError is { } hostKeyError) throw hostKeyError;
            if (e is OperationCanceledException) throw;
            throw MapConnect(e);
        }
    }

    public ValueTask DisposeAsync()
    {
        var client = Interlocked.Exchange(ref _client, null);
        client?.Dispose();
        return ValueTask.CompletedTask;
    }

    private string[] KnownHostsFiles() =>
        Settings.SystemKnownHostsPath is { } system ? [Settings.KnownHostsPath, system] : [Settings.KnownHostsPath];

    // The library calls this for every key it did not find in the files itself. Its own answer ("unknown" or
    // "changed") is not used, because it ignores unreadable files and lines it cannot parse.
    private async ValueTask<bool> CheckHostKeyAsync(HostAuthenticationContext context, CancellationToken ct)
    {
        var key = context.ConnectionInfo.ServerKey.Key;
        var text = key.ToString();
        if (_acceptedKey is not null) return _acceptedKey == text;   // Key exchange is repeated on long connections.
        var info = new HostKeyInfo(Settings.Host, Settings.Port, key.Type, "SHA256:" + key.SHA256FingerPrint);
        try
        {
            var base64 = text[(text.IndexOf(' ') + 1)..];
            switch (KnownHosts.Check(KnownHostsFiles(), info.Host, info.Port, info.KeyType, base64))
            {
                case HostKeyStatus.Trusted: break;
                case HostKeyStatus.Changed:
                    throw new MacScpException(ErrorKind.HostKeyChanged,
                        $"The key of {info.Host} is not the one recorded in {Settings.KnownHostsPath}. The server was reinstalled, or someone is " +
                        $"intercepting the connection. Offered: {info.KeyType} {info.Fingerprint}. Ask the server's administrator before removing the old line.");
                case HostKeyStatus.Revoked:
                    throw new MacScpException(ErrorKind.HostKeyRejected, $"The key of {info.Host} is marked as revoked in known_hosts.");
                default:
                    context.SuspendConnectTimeout();   // The user may take a while to compare a fingerprint.
                    var decision = Settings.Prompter is null ? HostKeyDecision.Reject
                                                             : await Settings.Prompter.DecideAsync(info, ct).ConfigureAwait(false);
                    context.ResumeConnectTimeout();
                    if (decision == HostKeyDecision.Reject)
                        throw new MacScpException(ErrorKind.HostKeyRejected, $"The key of {info.Host} was not trusted ({info.KeyType} {info.Fingerprint}).");
                    if (decision == HostKeyDecision.TrustAndSave)
                        KnownHosts.Add(Settings.KnownHostsPath, info.Host, info.Port, info.KeyType, base64);
                    break;
            }
            _acceptedKey = text;
            return true;
        }
        catch (MacScpException e) { _hostKeyError = e; return false; }
    }

    private static List<Credential> Credentials(Authentication authentication)
    {
        switch (authentication)
        {
            case Authentication.Password p:
                // Many servers only take the password through keyboard-interactive. Answer a single hidden
                // question once. Anything else (a one time code) is not something a saved password can answer.
                return [new PasswordCredential(p.Value), new KeyboardInteractiveCredential((c, _) => ValueTask.FromResult<IReadOnlyList<string>?>(
                    c.Attempt > 1 ? null : c.Prompts.Count == 0 ? [] : c.Prompts.Count == 1 && c.Prompts[0].IsSecret && c.Round == 1 ? [p.Value] : null))];
            case Authentication.KeyFile k:
                string head;
                try { using var reader = new StreamReader(k.Path); head = reader.ReadLine() ?? ""; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw MacScpException.Local($"Cannot read the key {k.Path}: {e.Message}", e); }
                if (head.StartsWith("PuTTY-User-Key-File", StringComparison.Ordinal))
                    throw MacScpException.Local($"{k.Path} is a PuTTY key. Convert it first: in PuTTYgen, open it and choose Conversions, Export OpenSSH key.");
                return [new PrivateKeyCredential(k.Path, k.Passphrase)];
            default:
                return [new SshAgentCredentials()];
        }
    }

    private MacScpException MapConnect(Exception e)
    {
        var where = $"{Settings.Host}:{Settings.Port}";
        if (e is SshConnectFailedException f)
        {
            var detail = f.InnerException?.Message ?? f.Message;
            switch (f.Reason)
            {
                case ConnectFailedReason.AuthenticationFailed:
                    return new(ErrorKind.AuthenticationFailed, Settings.Authentication switch
                    {
                        Authentication.Password => $"{where} did not accept the user name or password.",
                        Authentication.KeyFile { Passphrase: null } k => $"{where} did not accept the key {k.Path}, or the key needs a passphrase.",
                        Authentication.KeyFile k => $"{where} did not accept the key {k.Path}, or the passphrase is wrong.",
                        _ => $"{where} did not accept any key from the ssh agent. Check that the OpenSSH Authentication Agent service runs and holds your key (ssh-add -l).",
                    }, e);
                case ConnectFailedReason.Timeout: return new(ErrorKind.ConnectionFailed, $"{where} did not answer in time.", e);
                case ConnectFailedReason.NetworkFailed: return new(ErrorKind.ConnectionFailed, $"Cannot connect to {where}: {detail}", e);
                default: return new(ErrorKind.HandshakeFailed, $"Cannot set up a secure connection to {where}: {detail}", e);
            }
        }
        return new(ErrorKind.HandshakeFailed, $"Cannot open SFTP on {where}: {e.Message}", e);
    }

    // Runs one request with the operation timeout and turns library errors into ours.
    private async Task<T> RunAsync<T>(string path, Func<SftpClient, CancellationTokenSource, Task<T>> operation, CancellationToken ct)
    {
        if (path.Contains('\0')) throw MacScpException.Local("The path contains a NUL character.");
        var client = _client ?? throw new MacScpException(ErrorKind.NotConnected, "Not connected");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Settings.OperationTimeout);
        try { return await operation(client, timeout).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw TimedOut(); }
        catch (Exception e) when (Map(e, path) is { } mapped) { throw mapped; }
    }

    private Task RunAsync(string path, Func<SftpClient, CancellationToken, ValueTask> operation, CancellationToken ct) =>
        RunAsync(path, async (c, t) => { await operation(c, t.Token).ConfigureAwait(false); return true; }, ct);

    private MacScpException TimedOut() => new(ErrorKind.Ssh, $"{Settings.Host} stopped answering.");

    internal static MacScpException? Map(Exception e, string path) => e switch
    {
        MacScpException => null,
        SftpException { Error: SftpError.NoSuchFile } => MacScpException.NoSuchFile(path),
        SftpException { Error: SftpError.PermissionDenied } => MacScpException.PermissionDenied(path),
        SftpException s => new(ErrorKind.Sftp, $"The server refused ({s.Error}): {path}", e),
        SshException => new(ErrorKind.Ssh, $"The connection was lost: {e.Message}", e),
        ObjectDisposedException => new(ErrorKind.NotConnected, "Not connected", e),
        _ => null,
    };

    private static bool IsFailure(MacScpException e) => e.InnerException is SftpException { Error: SftpError.Failure };
}
