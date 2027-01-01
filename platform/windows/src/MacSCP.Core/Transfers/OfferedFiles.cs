using MacSCP.Core.Files;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Transfers;

/// <param name="Name">Below the folder of the drop, with backslashes. Every part of it is a plain name that Windows can hold.</param>
public sealed record OfferedItem(string Name, string RemotePath, FileEntry Entry);

/// <summary>
/// Files and folders of the server that another program may fetch, such as Explorer after a drop. Nothing is asked of the
/// server before somebody wants more than the names on screen. Uses a connection of its own, made when it is needed and closed when nobody reads.
/// </summary>
/// <param name="problem">Gets a text about everything that could not be handed over so far. Called on any thread.</param>
public sealed class OfferedFiles
{
    /// <summary>What a file descriptor of Windows can hold, without the zero at the end. A longer path is left out, never cut.</summary>
    public const int MaxName = 259;
    internal const int MaxItems = 100_000;
    private const string TooLong = "too long";

    private readonly SessionFactory _connect;
    private readonly string _folder;
    private readonly Action<string> _problem;
    private readonly SemaphoreSlim _connecting = new(1, 1), _listing = new(1, 1);
    private readonly Lock _lock = new();   // Guards what follows. Nothing is waited for under it.
    private readonly Dictionary<string, string> _problems = [];
    private readonly HashSet<string> _tooLong = [];
    private readonly HashSet<OfferedStream> _reading = [];
    private SftpSession? _session;
    private MacScpException? _refused;
    private Timer? _watch;
    private CancellationTokenSource _connects = new();   // Ends an attempt to connect.
    private bool _inUse, _ended, _refusalTold;
    private int _busy;
    private long _lastUse;
    private volatile IReadOnlyList<OfferedItem>? _all;

    public OfferedFiles(SessionFactory connect, string folder, IEnumerable<FileEntry> chosen, Action<string> problem)
    {
        (_connect, _folder, _problem) = (connect, folder, problem);
        Top = Usable("", folder, chosen);
    }

    /// <summary>What was chosen, as the list on screen has it. <see cref="ListAsync"/> begins with the same items in the same order.</summary>
    public IReadOnlyList<OfferedItem> Top { get; }

    /// <summary>After this time without a request the connection is closed. The next request opens another one.</summary>
    public TimeSpan IdleLimit { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Called once when the list cannot be had, on any thread. Explorer then does nothing and says nothing, so this must be seen.
    /// Not called when the user wanted it so.
    /// </summary>
    public Action<string>? NothingCopied { get; init; }

    // The same rules as for a folder in the queue: links are not followed, and a name Windows cannot hold is refused, not changed.
    private List<OfferedItem> Usable(string parent, string remoteParent, IEnumerable<FileEntry> entries)
    {
        var good = new List<OfferedItem>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            var name = parent.Length == 0 ? e.Name : $"{parent}\\{e.Name}";
            var path = PosixPath.Join(remoteParent, e.Name);
            var reason = !PosixPath.IsSafeName(e.Name) ? "the name cannot be used" : e.Kind switch
            {
                FileKind.Symlink => "a link, which is not followed",
                FileKind.Other => "not a regular file",
                _ => WindowsNames.Problem(e.Name) ?? (name.Length > MaxName ? TooLong : taken.Add(e.Name) ? null : "differs from another name only in upper and lower case"),
            };
            if (reason is null) good.Add(new(name, path, e));
            else if (reason == TooLong) lock (_lock) _tooLong.Add(path);
            else lock (_lock) _problems[path] = $"\"{e.Name}\": {reason}";
        }
        return good;
    }

    /// <summary>Everything, folders before what is in them. Read once, at the first call.</summary>
    public async Task<IReadOnlyList<OfferedItem>> ListAsync(CancellationToken ct = default)
    {
        await _listing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_all is { } known) return known;
            using var _ = Use();
            var session = await SessionAsync(ct).ConfigureAwait(false);
            try
            {
                // The list on screen may be old. What is gone now stays in, so that reading it gives an error and not silence.
                var now = (await session.ListAsync(_folder, ct).ConfigureAwait(false)).DistinctBy(e => e.Name).ToDictionary(e => e.Name);
                List<OfferedItem> all = [.. Top.Select(t => now.TryGetValue(t.Entry.Name, out var e) && e.Kind == t.Entry.Kind ? t with { Entry = e } : t)];
                var source = new RemoteSource(session, "");
                for (int i = 0; i < all.Count; i++)
                {
                    var folder = all[i];
                    if (!folder.Entry.IsDirectory) continue;
                    lock (_lock) _lastUse = Environment.TickCount64;
                    try
                    {
                        if (await source.FindAsync(folder.RemotePath, ct).ConfigureAwait(false) is not { IsDirectory: true }) throw MacScpException.Local("it is no longer a folder");
                        var (entries, hidden) = await source.ListCountingAsync(folder.RemotePath, ct).ConfigureAwait(false);
                        if (hidden > 0) lock (_lock) _problems[folder.RemotePath] = $"\"{folder.Entry.Name}\": {hidden:N0} names in it cannot be used";
                        all.AddRange(Usable(folder.Name, folder.RemotePath, entries.OrderBy(e => e.Name, StringComparer.Ordinal)));
                    }
                    catch (MacScpException e) when (!IsBroken(e)) { lock (_lock) _problems[folder.RemotePath] = $"\"{folder.Entry.Name}\": {e.Message}"; }
                    if (all.Count > MaxItems) throw MacScpException.Local($"There are more than {MaxItems:N0} files. Copy them to the other pane instead");
                }
                _all = all;
            }
            catch (MacScpException e) when (IsBroken(e)) { Drop(session); throw; }
            Tell();
            return _all;
        }
        catch (MacScpException e) { Refuse(e); Rest(); throw; }   // Without a list nobody copies.
        finally { _listing.Release(); }
    }

    /// <summary>For one item of <see cref="ListAsync"/>. The file is opened at the first read.</summary>
    public OfferedStream Open(OfferedItem item) => new(this, item);

    /// <summary>The connection is at fault, not the file.</summary>
    public static bool IsBroken(MacScpException e) => e.Kind is ErrorKind.Ssh or ErrorKind.NotConnected or ErrorKind.ConnectionFailed or ErrorKind.HandshakeFailed;

    internal async Task<SftpSession> SessionAsync(CancellationToken ct)
    {
        await _connecting.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CancellationTokenSource stop;
            lock (_lock)
            {
                if (_ended) throw new MacScpException(ErrorKind.NotConnected, "The connection was closed in MacSCP");
                if (_session is not null) return _session;
                if (_refused is not null) throw _refused;
                stop = _connects;
            }
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
            SftpSession made;
            // A login that was refused is not tried again for each file: that could lock the account, or ask the user each time.
            try { made = await _connect(both.Token).ConfigureAwait(false); }
            catch (MacScpException e) when (e.Kind is ErrorKind.AuthenticationFailed or ErrorKind.LoginCancelled or ErrorKind.HostKeyChanged or ErrorKind.HostKeyRejected) { lock (_lock) _refused = e; throw; }
            lock (_lock) if (_connects == stop) return _session = made;   // Else it was closed meanwhile, even if the stop is still on its way.
            await made.DisposeAsync().ConfigureAwait(false);   // It came too late.
            throw new OperationCanceledException(stop.Token);
        }
        finally { _connecting.Release(); }
    }

    /// <summary>A connection that broke. The next request makes another one.</summary>
    internal void Drop(SftpSession session)
    {
        lock (_lock) if (_session == session) _session = null;
        _ = session.DisposeAsync();
    }

    internal readonly struct Using(OfferedFiles files) : IDisposable
    {
        public void Dispose() { lock (files._lock) { files._busy--; files._lastUse = Environment.TickCount64; } }
    }

    internal Using Use()
    {
        lock (_lock)
        {
            _busy++;
            if (_ended) return new(this);
            _inUse = true;
            _watch ??= new(_ => RestWhenIdle(), null, IdleLimit / 4, IdleLimit / 4);
        }
        return new(this);
    }

    /// <summary>A program begins to copy. It counts from now on, not only from its first request.</summary>
    public void Taken() => Use().Dispose();

    internal void Reads(OfferedStream stream, bool yes) { lock (_lock) if (yes) _reading.Add(stream); else _reading.Remove(stream); }

    private void RestWhenIdle()
    {
        lock (_lock) if (_busy > 0 || Environment.TickCount64 - _lastUse < IdleLimit.TotalMilliseconds) return;
        Rest();
    }

    /// <summary>Stops all reading and closes the connection. Whoever reads again gets a new one, from where the reading stopped.</summary>
    public void Rest() => _ = CloseAsync(false);

    /// <summary>As <see cref="Rest"/>, but for good: whoever reads again gets an error, and no connection is made any more.</summary>
    public Task EndAsync() => CloseAsync(true);

    private async Task CloseAsync(bool forGood)
    {
        OfferedStream[] reading; SftpSession? session; Timer? watch; CancellationTokenSource connects;
        lock (_lock)
        {
            (reading, session, watch, connects) = ([.. _reading], _session, _watch, _connects);
            _reading.Clear();
            (_session, _watch, _connects, _inUse) = (null, null, new(), false);
            _ended |= forGood;
        }
        watch?.Dispose();
        connects.Cancel();
        foreach (var r in reading) r.Stop();
        if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Somebody is copying. When <see cref="Taker"/> knows, its word counts. Otherwise from <see cref="Taken"/> or the first request until <see cref="Rest"/>, so a reader
    /// that says nothing at its end counts until the idle limit, and one that waits longer for its user no more.
    /// </summary>
    public bool IsInUse
    {
        get
        {
            lock (_lock) if (_ended) return false;
            if (Taker?.Invoke() is { } copies) return copies;
            lock (_lock) return _inUse;
        }
    }

    /// <summary>Tells whether the program that took the files still copies, also while it asks for nothing. Null when that cannot be told.</summary>
    public Func<bool?>? Taker { get; set; }

    public bool IsConnected { get { lock (_lock) return _session is not null; } }

    internal void Failed(string path, MacScpException e) { lock (_lock) _problems[path] = e.Message; Tell(); }
    internal void Arrived(string path) { lock (_lock) _problems.Remove(path); }

    private void Tell()
    {
        var parts = new List<string>();
        lock (_lock)
        {
            if (_problems.Count > 0) parts.Add(string.Join("; ", _problems.Values.Take(3)) + (_problems.Count > 3 ? $"; and {_problems.Count - 3:N0} more" : ""));
            if (_tooLong.Count > 0)
                parts.Add((_tooLong.Count == 1 ? "1 path is" : $"{_tooLong.Count:N0} paths are") + $" too long for Explorer, which takes at most {MaxName} characters from a drag. Copy the folder to the other pane, where long paths arrive too");
        }
        if (parts.Count > 0) _problem("Not everything was copied. " + string.Join(". ", parts));
    }

    private void Refuse(MacScpException e)
    {
        bool tell;
        lock (_lock)
        {
            tell = !_refusalTold && !_ended && e.Kind != ErrorKind.LoginCancelled;
            _refusalTold |= tell;
        }
        _problem("Nothing was copied. " + e.Message);
        if (tell) NothingCopied?.Invoke(e.Message);
    }
}
