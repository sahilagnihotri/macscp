namespace MacSCP.Core.Sftp;

/// <summary>
/// Opens the sessions of one site, each with a connection of its own. When the server asked the user something, such as a one time code, the later sessions
/// use the connection that is logged in already, because the user would have to answer again for each.
/// Some servers allow one session for each connection. There the user logs in once more, and that second connection serves the transfers one after the other.
/// </summary>
public sealed class SessionOpener(ConnectionSettings settings) : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _one = new(1, 1);   // One question at a time, and the others use what it leads to.
    private const int MaxLogins = 2;
    private readonly List<SftpSession.Link> _kept = [];
    private MacScpException? _refused;
    private int _refusals;
    private bool _closed;

    /// <summary>The user had to answer something, so a login cannot be repeated without them.</summary>
    public bool AsksUser { get; private set; }

    /// <summary>A connected session. The caller disposes it.</summary>
    public async Task<SftpSession> OpenAsync(CancellationToken ct = default)
    {
        if (!AsksUser) return await LogInAsync(false, ct).ConfigureAwait(false);
        int before = _refusals;
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<SftpSession.Link> links;
            lock (_lock) links = [.. _kept.Where(l => l.IsAlive)];
            int full = 0;
            foreach (var link in links.Where(l => l.TryShare()))
            {
                if (await SftpSession.OverAsync(settings, link, ct).ConfigureAwait(false) is { } session) return session;
                full++;
            }
            // Whoever waited while the user said no, or was refused, does not ask the same again.
            if (_refusals != before) throw new MacScpException(_refused!.Kind, _refused.Message, _refused);
            if (full >= MaxLogins) throw new MacScpException(ErrorKind.ConnectionFailed, $"{settings.Host} allows only one session for each login, and all are in use. Wait until a transfer has ended and try again.");
            return await LogInAsync(full > 0, ct).ConfigureAwait(false);
        }
        finally { _one.Release(); }
    }

    private async Task<SftpSession> LogInAsync(bool further, CancellationToken ct)
    {
        var session = new SftpSession(settings) { IsRepeated = AsksUser && !further, IsFurther = further };
        try { await session.ConnectAsync(ct).ConfigureAwait(false); }
        catch (MacScpException e)
        {
            if (session.AskedUser) AsksUser = true;
            if (e.Kind is ErrorKind.AuthenticationFailed or ErrorKind.LoginCancelled) lock (_lock) (_refused, _refusals) = (e, _refusals + 1);
            throw;
        }
        if (!session.AskedUser) return session;
        AsksUser = true;
        List<SftpSession.Link> broken;
        lock (_lock)
        {
            broken = [.. _kept.Where(l => !l.IsAlive)];
            _kept.RemoveAll(broken.Contains);
            if (!_closed && session.Shared is { } link && link.TryShare()) _kept.Add(link);
        }
        broken.ForEach(l => l.Release());
        return session;
    }

    /// <summary>Lets go of the connections. Each closes when its last session does.</summary>
    public ValueTask DisposeAsync()
    {
        List<SftpSession.Link> kept;
        lock (_lock)
        {
            kept = [.. _kept];
            _kept.Clear();
            _closed = true;
        }
        kept.ForEach(l => l.Release());
        return ValueTask.CompletedTask;
    }
}
