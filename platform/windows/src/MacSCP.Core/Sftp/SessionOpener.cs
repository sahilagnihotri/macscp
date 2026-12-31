namespace MacSCP.Core.Sftp;

/// <summary>
/// Opens the sessions of one site, each with a connection of its own. When the server asked the user something, such as a one time code, the later sessions
/// use the connection that is logged in already, because the user would have to answer again for each.
/// </summary>
public sealed class SessionOpener(ConnectionSettings settings) : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _one = new(1, 1);   // One question at a time, and the others use what it leads to.
    private SftpSession.Link? _kept;
    private MacScpException? _refused;
    private int _refusals;
    private bool _closed;

    /// <summary>The user had to answer something, so a login cannot be repeated without them.</summary>
    public bool AsksUser { get; private set; }

    /// <summary>A connected session. The caller disposes it.</summary>
    public async Task<SftpSession> OpenAsync(CancellationToken ct = default)
    {
        if (!AsksUser) return await LogInAsync(ct).ConfigureAwait(false);
        int before = _refusals;
        SftpSession.Link? link = null;
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                if (_kept is { IsAlive: true } kept && kept.TryShare()) link = kept;
                // Whoever waited while the user said no, or was refused, does not ask the same again.
                else if (_refusals != before) throw new MacScpException(_refused!.Kind, _refused.Message, _refused);
            }
            if (link is null) return await LogInAsync(ct).ConfigureAwait(false);
        }
        finally { _one.Release(); }
        return await SftpSession.OverAsync(settings, link, ct).ConfigureAwait(false);
    }

    private async Task<SftpSession> LogInAsync(CancellationToken ct)
    {
        var session = new SftpSession(settings) { IsRepeated = AsksUser };
        try { await session.ConnectAsync(ct).ConfigureAwait(false); }
        catch (MacScpException e)
        {
            if (session.AskedUser) AsksUser = true;
            if (e.Kind is ErrorKind.AuthenticationFailed or ErrorKind.LoginCancelled) lock (_lock) (_refused, _refusals) = (e, _refusals + 1);
            throw;
        }
        if (!session.AskedUser) return session;
        AsksUser = true;
        SftpSession.Link? old;
        lock (_lock)
        {
            old = _kept;
            _kept = !_closed && session.Shared is { } link && link.TryShare() ? link : null;
        }
        old?.Release();
        return session;
    }

    /// <summary>Lets go of the connection. It closes when its last session does.</summary>
    public ValueTask DisposeAsync()
    {
        SftpSession.Link? kept;
        lock (_lock) (kept, _kept, _closed) = (_kept, null, true);
        kept?.Release();
        return ValueTask.CompletedTask;
    }
}
