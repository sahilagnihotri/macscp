using System.Text;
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

    // After this many the server has given up as well. It gives time to confirm the login on a phone.
    private static readonly TimeSpan AfterAnAnswer = TimeSpan.FromMinutes(2);

    private SftpClient? _client;
    private Link? _link;
    private string? _acceptedKey;
    private MacScpException? _hostKeyError;

    public ConnectionSettings Settings { get; } = settings;
    public bool IsConnected => _client is not null;
    /// <summary>The server wanted something from the user, so the same login cannot be repeated without them.</summary>
    public bool AskedUser { get; private set; }
    /// <summary>One of those questions was for a password. Which one the server accepted in the end is not known.</summary>
    public bool AskedPassword { get; private set; }
    internal bool IsRepeated { get; init; }
    internal bool IsFurther { get; init; }
    internal Link? Shared => _link;

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (_client is not null) throw new MacScpException(ErrorKind.AlreadyConnected, "Already connected");
        // The library ends the login when a text of the server is not valid UTF-8. That text is not worth a login, so it is tried once more without listening.
        if (!await LogInAsync(Settings.ServerSays is not null, ct).ConfigureAwait(false)) await LogInAsync(false, ct).ConfigureAwait(false);
    }

    /// <returns>False when a text of the server could not be read, which happens only while listening.</returns>
    private async Task<bool> LogInAsync(bool listen, CancellationToken ct)
    {
        _hostKeyError = null;
        var known = KnownHostsFiles();
        // Not the limit of the library, which goes on where it stopped: after an answer the server may need longer than before it.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var talk = new LoginConversation(Settings, (Settings.Authentication as Authentication.Password)?.Value, IsRepeated, waiting =>
            limit.CancelAfter(waiting ? Timeout.InfiniteTimeSpan : Settings.ConnectTimeout > AfterAnAnswer ? Settings.ConnectTimeout : AfterAnAnswer), IsFurther);
        var ssh = new SshClient(new SshClientSettings
        {
            HostName = Settings.Host,
            Port = Settings.Port,
            UserName = Settings.Username,
            Credentials = Credentials(Settings.Authentication, talk),
            ConnectTimeout = TimeSpan.FromDays(1),
            KeepAliveInterval = TimeSpan.FromSeconds(10),
            KeepAliveCountMax = 3,
            AutoReconnect = false,
            UserKnownHostsFilePaths = [known[0]],
            GlobalKnownHostsFilePaths = [.. known.Skip(1)],
            UpdateKnownHostsFileAfterAuthentication = false,
            HostAuthentication = (context, t) => CheckHostKeyAsync(context, limit, t),
            SetNonInteractiveWhenConsoleIsRedirected = false,
            BannerHandler = listen ? c => talk.Hear(c.Message, mayWait: false) : null,
        }, talk);
        limit.CancelAfter(Settings.ConnectTimeout);
        try
        {
            await ssh.ConnectAsync(limit.Token).ConfigureAwait(false);
            _client = await ssh.OpenSftpClientAsync(limit.Token).ConfigureAwait(false);
            _link = new(ssh);
            return true;
        }
        catch (Exception e)
        {
            ssh.Dispose();
            if (_hostKeyError is { } hostKeyError) throw hostKeyError;
            ct.ThrowIfCancellationRequested();
            if (talk.Cancelled) throw new MacScpException(ErrorKind.LoginCancelled, $"The login on {Where} was cancelled.");
            if (limit.IsCancellationRequested) throw new MacScpException(ErrorKind.ConnectionFailed, $"{Where} did not answer in time.", e);
            if (listen && !talk.Asked && IsUnreadableText(e)) return false;
            throw MapConnect(e, talk);
        }
        finally { (AskedUser, AskedPassword) = (talk.Asked || talk.NeededPage, talk.AskedPassword); }
    }

    private static bool IsUnreadableText(Exception? e)
    {
        for (; e is not null; e = e.InnerException) if (e is InvalidDataException) return true;   // Measured with a banner in Latin-1.
        return false;
    }

    /// <summary>A session of its own over a connection that is logged in. Takes over the share of the caller, also when it fails.</summary>
    /// <returns>Null when the server allows no further session on this connection.</returns>
    internal static async Task<SftpSession?> OverAsync(ConnectionSettings settings, Link link, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(settings.ConnectTimeout);
        var session = new SftpSession(settings) { AskedUser = true };
        try { session._client = await link.Client.OpenSftpClientAsync(limit.Token).ConfigureAwait(false); }
        catch (Exception e)
        {
            bool alive = link.IsAlive;
            link.Release();
            ct.ThrowIfCancellationRequested();
            if (alive && e is SshChannelException) return null;
            throw new MacScpException(ErrorKind.ConnectionFailed, e is OperationCanceledException ? $"{session.Where} did not answer in time." : $"{session.Where} opens no further session: {e.Message}", e);
        }
        session._link = link;
        return session;
    }

    /// <summary>One SSH connection and how many use it. The last one closes it.</summary>
    internal sealed class Link(SshClient client)
    {
        private readonly Lock _lock = new();
        private int _users = 1;
        public SshClient Client => client;
        public bool IsAlive { get { lock (_lock) return _users > 0 && !client.Disconnected.IsCancellationRequested; } }
        public bool TryShare() { lock (_lock) { if (_users == 0) return false; _users++; return true; } }
        public void Release() { lock (_lock) if (--_users > 0) return; client.Dispose(); }
    }

    public ValueTask DisposeAsync()
    {
        var client = Interlocked.Exchange(ref _client, null);
        client?.Dispose();
        Interlocked.Exchange(ref _link, null)?.Release();
        return ValueTask.CompletedTask;
    }

    private string Where => $"{Settings.Host}:{Settings.Port}";

    private string[] KnownHostsFiles() =>
        Settings.SystemKnownHostsPath is { } system ? [Settings.KnownHostsPath, system] : [Settings.KnownHostsPath];

    // The library calls this for every key it did not find in the files itself. Its own answer ("unknown" or
    // "changed") is not used, because it ignores unreadable files and lines it cannot parse.
    private async ValueTask<bool> CheckHostKeyAsync(HostAuthenticationContext context, CancellationTokenSource limit, CancellationToken ct)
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
                    limit.CancelAfter(Timeout.InfiniteTimeSpan);   // The user may take a while to compare a fingerprint.
                    var decision = Settings.Prompter is null ? HostKeyDecision.Reject
                                                             : await Settings.Prompter.DecideAsync(info, ct).ConfigureAwait(false);
                    limit.CancelAfter(Settings.ConnectTimeout);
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

    private static List<Credential> Credentials(Authentication authentication, LoginConversation talk)
    {
        // Many servers only take the password in a conversation, and there they can ask for more. So that comes first, as in ssh.
        Credential[] asked =
        [
            new KeyboardInteractiveCredential((c, ct) => talk.AnswerAsync(c.Title, c.Instruction, [.. c.Prompts.Select(p => new LoginPrompt(p.Text, p.IsSecret))], c.Attempt, ct)),
            new PasswordCredential((c, ct) => talk.PasswordAsync(c.Attempt, ct)),
        ];
        switch (authentication)
        {
            case Authentication.Password:
                return [new NoCredential(), .. asked];   // The server answers the first one with what it takes, so that a kind of login it does not know is no failed try.
            case Authentication.KeyFile k:
                string head;
                try { using var reader = new StreamReader(k.Path); head = reader.ReadLine() ?? ""; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw MacScpException.Local($"Cannot read the key {k.Path}: {e.Message}", e); }
                if (head.StartsWith("PuTTY-User-Key-File", StringComparison.Ordinal))
                    throw MacScpException.Local($"{k.Path} is a PuTTY key. Convert it first: in PuTTYgen, open it and choose Conversions, Export OpenSSH key.");
                return [new PrivateKeyCredential(k.Path, k.Passphrase), .. asked];
            default:
                return [new SshAgentCredentials(), .. asked];
        }
    }

    private MacScpException MapConnect(Exception e, LoginConversation talk)
    {
        var where = Where;
        if (e is SshConnectFailedException f)
        {
            var detail = f.InnerException?.Message ?? f.Message;
            switch (f.Reason)
            {
                case ConnectFailedReason.AuthenticationFailed when talk.Asked:
                    return new(ErrorKind.AuthenticationFailed, $"{where} did not accept the login. The password or one of your answers was wrong, or a code was too old or used before.", e);
                case ConnectFailedReason.AuthenticationFailed when talk.Unanswered:
                    return new(ErrorKind.AuthenticationFailed, $"{where} asks for more than a password or a key, for example a one time code, and nobody was there to answer.", e);
                case ConnectFailedReason.AuthenticationFailed when talk.Partial:
                    return new(ErrorKind.AuthenticationFailed, $"{where} accepted the first step of the login, and then wants another kind of login that MacSCP cannot give.", e);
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
        if (!CanSend(path)) throw NotUtf8(path);
        var client = _client ?? throw new MacScpException(ErrorKind.NotConnected, "Not connected");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Settings.OperationTimeout);
        try { return await operation(client, timeout).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw TimedOut(); }
        catch (Exception e) when (Map(e, path) is { } mapped) { throw mapped; }
    }

    private Task RunAsync(string path, Func<SftpClient, CancellationToken, ValueTask> operation, CancellationToken ct) =>
        RunAsync(path, async (c, t) => { await operation(c, t.Token).ConfigureAwait(false); return true; }, ct);

    /// <summary>
    /// The library reads and writes names as UTF-8 only, and puts U+FFFD for each byte that is none. Such a name does not lead back to its file, and can be
    /// the real name of another one. So no request is made with it. Half a surrogate pair, which Windows allows in a name, is no UTF-8 either.
    /// </summary>
    internal static bool CanSend(string path)
    {
        foreach (var rune in path.EnumerateRunes()) if (rune == Rune.ReplacementChar) return false;   // Also given for half a pair.
        return true;
    }

    private static MacScpException NotUtf8(string path, Exception? e = null) =>
        MacScpException.Local($"{path}: this name, or the one it leads to, has letters that are not UTF-8. MacSCP cannot reach such a file without the risk of taking another one. Rename it on the server with another program.", e);

    private MacScpException TimedOut() => new(ErrorKind.Ssh, $"{Settings.Host} stopped answering.");

    internal static MacScpException? Map(Exception e, string path) => e switch
    {
        MacScpException => null,
        SftpException { Error: SftpError.NoSuchFile } => MacScpException.NoSuchFile(path),
        SftpException { Error: SftpError.PermissionDenied } => MacScpException.PermissionDenied(path),
        SftpException s => new(ErrorKind.Sftp, $"The server refused ({s.Error}): {path}", e),
        SshException => new(ErrorKind.Ssh, $"The connection was lost: {e.Message}", e),
        DecoderFallbackException or EncoderFallbackException => NotUtf8(path, e),
        InvalidDataException => MacScpException.Local($"The server sent a name that is not allowed: {path}", e),
        ObjectDisposedException => new(ErrorKind.NotConnected, "Not connected", e),
        _ => null,
    };

    private static bool IsFailure(MacScpException e) => e.InnerException is SftpException { Error: SftpError.Failure };
}
