namespace MacSCP.Core.Sftp;

/// <summary>
/// Opens the sessions of one site, each with a connection of its own. When the server asked the user something, such as a one time code, the later sessions
/// use the connection that is logged in already, because the user would have to answer again for each.
/// Some servers allow one session for each connection. There the user logs in once more, and that second connection serves the transfers one after the other.
/// Files dragged to another program do not wait for the transfers: when both want a connection at the same time, the user logs in a third time.
/// </summary>
public sealed class SessionOpener(ConnectionSettings settings) : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _one = new(1, 1);   // One question at a time, and the others use what it leads to.
    private const int MaxLogins = 3;   // The list, the transfers, and a drag.
    private enum Use { ListOrTransfer, Drag }
    private readonly List<SftpSession.Link> _kept = [];
    // Only for servers with one session for each connection: whom a further login was made for, and who uses which connection now. Both only while holding _one.
    private readonly Dictionary<SftpSession.Link, Use> _madeFor = [];
    private readonly List<(SftpSession Session, Use Use)> _given = [];
    private MacScpException? _refused;
    private int _refusals;
    private bool _closed;

    /// <summary>The user had to answer something, so a login cannot be repeated without them.</summary>
    public bool AsksUser { get; private set; }

    /// <summary>A connected session. The caller disposes it.</summary>
    public Task<SftpSession> OpenAsync(CancellationToken ct = default) => OpenAsync(Use.ListOrTransfer, ct);

    /// <summary>As <see cref="OpenAsync(CancellationToken)"/>, for files that are dragged to another program.</summary>
    public Task<SftpSession> OpenForDragAsync(CancellationToken ct = default) => OpenAsync(Use.Drag, ct);

    private async Task<SftpSession> OpenAsync(Use use, CancellationToken ct)
    {
        if (!AsksUser) return await LogInAsync(false, ct).ConfigureAwait(false);
        int before = _refusals;
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<SftpSession.Link> links;
            lock (_lock) links = [.. _kept.Where(l => l.IsAlive)];
            _given.RemoveAll(g => !g.Session.IsConnected || g.Session.Shared is not { IsAlive: true });
            foreach (var gone in _madeFor.Keys.Except(links).ToList()) _madeFor.Remove(gone);
            bool IsOwn(SftpSession.Link l) => _madeFor.TryGetValue(l, out var made) && made == use;
            // Who has a session already leaves the connection of the other alone.
            bool has = _given.Any(g => g.Use == use);
            int full = 0;
            foreach (var link in links.Where(l => IsOwn(l) || !_madeFor.ContainsKey(l) || !has).OrderByDescending(IsOwn).Where(l => l.TryShare()))
            {
                if (await SftpSession.OverAsync(settings, link, ct).ConfigureAwait(false) is { } session)
                {
                    _given.Add((session, use));
                    return session;
                }
                full++;
            }
            // Whoever waited while the user said no, or was refused, does not ask the same again.
            if (_refusals != before) throw new MacScpException(_refused!.Kind, _refused.Message, _refused);
            bool wait = links.Count >= MaxLogins;
            if (links.FirstOrDefault(IsOwn) is { } own)
            {
                // Lent to the other while it was free: that one keeps it, and a new login replaces it. Otherwise it is free again soon.
                if (_given.Any(g => g.Session.Shared == own && g.Use != use)) _madeFor[own] = use == Use.Drag ? Use.ListOrTransfer : Use.Drag;
                else wait = true;
            }
            if (full > 0 && wait) throw new MacScpException(ErrorKind.ConnectionFailed, $"{settings.Host} allows only one session for each login, and all are in use. Wait until a transfer has ended and try again.");
            var made = await LogInAsync(full > 0, ct).ConfigureAwait(false);
            if (full > 0 && made.Shared is { } further) _madeFor[further] = use;
            _given.Add((made, use));
            return made;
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
