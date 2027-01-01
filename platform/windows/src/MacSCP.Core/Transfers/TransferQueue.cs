using MacSCP.Core.Files;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Transfers;

/// <summary>
/// The transfer queue and its workers. Each worker owns one session and runs one job at a time. Sessions are
/// closed when there is nothing to do. All state is guarded by one lock, and <see cref="Changed"/> is raised
/// while it is held: handlers must only hand the news on (post to the UI), never call back or block.
/// The work for one job must not grow with the number of jobs in the list, so what is asked often is kept apart:
/// the queued jobs, the running ones, and how many are active.
/// </summary>
public sealed class TransferQueue : IAsyncDisposable
{
    private sealed class Entry(TransferJob job, long order)
    {
        public readonly long Order = order;  // As in the list. A job that is put back gets its old turn.
        public TransferJob Job = job;
        public CancellationTokenSource? Stop;
        public TransferState StopAs;          // Paused or Cancelled, once a stop was asked for.
        public DateTime NotBefore;
        public bool Finishing;               // Its work is done, only the bookkeeping is left.
        public string? Claim;                // The destination file, while the job runs.
        public int Failures;                 // Network errors in a row without a new byte in between.
        public long Furthest;
        public FileStamp? Replace = job.Request.Replaces;   // The user said to replace this file. Holds for another try, while it is still the same file.
        public bool ReplaceLink;             // What they saw then was a link.
    }

    private readonly Lock _lock = new();
    private readonly SessionFactory _connect;
    private readonly IConflictResolver? _resolver;
    private readonly int _maxRetries;
    private readonly TimeSpan _retryDelay;
    private readonly LocalSource _local;
    private readonly LinkedList<Entry> _entries = [];        // In the order they came.
    private readonly Dictionary<Guid, LinkedListNode<Entry>> _byId = [];
    private readonly SortedSet<Entry> _queued = new(Comparer<Entry>.Create((a, b) => a.Order.CompareTo(b.Order)));
    private readonly List<Entry> _running = [];              // Those with a worker, so never more than there are workers.
    private readonly Dictionary<Guid, int> _active = [];     // How many jobs of each root are active. None is no entry.
    private long _added;
    private readonly Dictionary<Guid, List<TransferJob>> _movedFolders = [];   // By root: source folders to remove once they are empty.
    private readonly PartFiles _parts = new();
    private readonly SemaphoreSlim _prompt = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly List<Task> _workers = [];
    private readonly int _maxConcurrent;
    private DateTime _offlineUntil;                          // No connection at all: nobody tries before this.
    private int _working, _connected, _logins;               // Workers, those with an open session, and how often one was opened.
    private TaskCompletionSource _work = NewSignal(), _idle = NewSignal();
    private readonly Dictionary<(Guid Batch, bool Links), ConflictAction> _answers = [];   // "Do the same for all", per batch. Whoever said it about a file did not mean links.
    private ConflictPolicy _policy;

    public event Action<TransferChange, TransferJob>? Changed;
    /// <summary>State changes the state machine refused. Always zero unless there is a bug.</summary>
    public int RefusedTransitions { get; private set; }
    /// <summary>How many queued jobs the workers looked at to find their next one. For tests.</summary>
    internal long Looked { get; private set; }
    /// <summary>Called when a source folder was read, before anything is done with its list. For tests, which have no other way to meet that moment.</summary>
    internal Action<string>? Listed { get; init; }
    /// <summary>Another number after every change that <see cref="Unfinished"/> tells about. Progress is none.</summary>
    internal long Revision { get { lock (_lock) return field; } private set; }

    /// <param name="remover">Deletes local originals after a move.</param>
    public TransferQueue(SessionFactory connect, IConflictResolver? resolver = null, ConflictPolicy policy = ConflictPolicy.Ask,
                         int maxConcurrent = 2, int maxRetries = 2, TimeSpan? retryDelay = null, ILocalRemover? remover = null)
    {
        _local = new(remover ?? new TransferRunner.NoRemover());
        (_connect, _resolver, _policy, _maxRetries) = (connect, resolver, policy, maxRetries);
        _maxConcurrent = Math.Max(1, maxConcurrent);
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(2);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConflictPolicy Policy { get { lock (_lock) return _policy; } set { lock (_lock) _policy = value; } }
    public IReadOnlyList<TransferJob> Snapshot() { lock (_lock) return [.. _entries.Select(e => e.Job)]; }
    public TransferJob? Find(Guid id) { lock (_lock) return Get(id)?.Job; }
    public bool IsIdle { get { lock (_lock) return _active.Count == 0; } }
    private Entry? Get(Guid id) => _byId.GetValueOrDefault(id)?.Value;

    // ---- user actions

    public IReadOnlyList<Guid> Enqueue(params IEnumerable<TransferRequest> requests) => Enqueue(requests, null);

    /// <param name="sourceFolder">Where the folder around the sources really was when the user picked them. If it is elsewhere by the time a job starts, the job fails.</param>
    public IReadOnlyList<Guid> Enqueue(IEnumerable<TransferRequest> requests, string? sourceFolder) => Enqueue(requests.Select(r => (r, sourceFolder)));

    /// <summary>For sources in several folders. All of them are one batch for "do the same for the rest".</summary>
    public IReadOnlyList<Guid> Enqueue(IEnumerable<(TransferRequest Request, string? SourceFolder)> requests) => Enqueue(requests.Select(r => new PickedTransfer(r.Request, r.SourceFolder)));

    /// <summary>What was refused is only listed, with the reason.</summary>
    public IReadOnlyList<Guid> Enqueue(IEnumerable<PickedTransfer> picked)
    {
        lock (_lock)
        {
            if (_shutdown.IsCancellationRequested) return [];
            var batch = Guid.NewGuid();
            var added = picked.Select(p => Add(new TransferJob(Guid.NewGuid(), p.Request) { Batch = batch, SourceFolder = p.SourceFolder, State = p.Refused is null ? TransferState.Queued : TransferState.Skipped, Reason = p.Refused })).ToList();
            StartWorkers();
            Wake();
            return added;
        }
    }

    // Also those that left because the server took no more sessions then.
    private void StartWorkers()
    {
        _workers.RemoveAll(w => w.IsCompleted);
        for (; _working < _maxConcurrent; _working++) _workers.Add(Task.Run(WorkAsync));
    }

    private Guid Add(TransferJob job)
    {
        var e = new Entry(job, _added++);
        _byId.Add(job.Id, _entries.AddLast(e));
        Revision++;
        Count(e, true);
        Changed?.Invoke(TransferChange.Added, job);
        return job.Id;
    }

    public void Pause(Guid id) => Stop(id, TransferState.Paused);
    public void Cancel(Guid id) => Stop(id, TransferState.Cancelled);

    private void Stop(Guid id, TransferState state)
    {
        CancellationTokenSource? stop = null;
        lock (_lock)
        {
            if (Get(id) is not { } e) return;
            if (e.Job.State is TransferState.Running or TransferState.WaitingForDecision)
            {
                if (e.StopAs != TransferState.Cancelled) e.StopAs = state;   // Cancel wins over pause.
                stop = e.Stop;
            }
            else if (e.Job.State.CanMoveTo(state)) { Move(e, state); SignalIdle(); }
        }
        // Outside the lock: cancelling runs callbacks.
        try { stop?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Resume(Guid id) => Requeue(id, TransferState.Paused);

    /// <summary>Puts a failed or cancelled job back. A kept part file is continued if the source is unchanged.</summary>
    public void Retry(Guid id) => Requeue(id, TransferState.Failed, TransferState.Cancelled);

    private void Requeue(Guid id, params TransferState[] from)
    {
        lock (_lock)
        {
            if (_shutdown.IsCancellationRequested || Get(id) is not { } e || !from.Contains(e.Job.State)) return;
            (e.NotBefore, e.Failures, e.Furthest, _offlineUntil) = (default, 0, 0, default);
            foreach (var key in new[] { (e.Job.Batch, false), (e.Job.Batch, true) })
                if (_answers.GetValueOrDefault(key) == ConflictAction.Cancel) _answers.Remove(key);   // Changed their mind, so ask.
            Move(e, TransferState.Queued, j => j with { Attempts = 0, IsLeftOver = false, Reason = null, BytesPerSecond = 0, Remaining = null });
            StartWorkers();
            Wake();
        }
    }

    /// <summary>Removes a job that is not queued or running from the list. False when it is still active.</summary>
    public bool Remove(Guid id)
    {
        lock (_lock)
        {
            if (Get(id) is not { } e || e.Job.State.IsActive()) return false;
            _byId.Remove(id, out var node);
            _entries.Remove(node!);
            Revision++;
            Changed?.Invoke(TransferChange.Removed, e.Job);
            return true;
        }
    }

    public void ClearFinished()
    {
        foreach (var job in Snapshot().Where(j => j.State is TransferState.Done or TransferState.Skipped)) Remove(job.Id);
    }

    // ---- from one run to the next

    /// <summary>What is not done yet, and the source folders that wait for the end of a move.</summary>
    internal (long Revision, IReadOnlyList<TransferJob> Jobs, IReadOnlyList<TransferJob> MovedFolders) Unfinished()
    {
        lock (_lock)
            return (Revision, [.. _entries.Select(e => e.Job).Where(j => j.State is not (TransferState.Done or TransferState.Skipped or TransferState.Cancelled))], [.. _movedFolders.Values.SelectMany(f => f)]);
    }

    /// <summary>Puts jobs of an earlier run into the list. None of them starts by itself. False when the queue has ended.</summary>
    internal bool Restore(IEnumerable<TransferJob> jobs, IEnumerable<TransferJob> movedFolders)
    {
        lock (_lock)
        {
            if (_shutdown.IsCancellationRequested) return false;
            foreach (var job in jobs) if (!_byId.ContainsKey(job.Id)) Add(job.State is TransferState.Failed ? job : job with { State = TransferState.Paused });
            foreach (var folder in movedFolders)
            {
                if (!_movedFolders.TryGetValue(folder.Root, out var known)) _movedFolders.Add(folder.Root, known = []);
                if (!known.Exists(k => k.Id == folder.Id)) known.Add(folder);
            }
            return true;
        }
    }

    // ---- waiting and stopping

    public Task WaitUntilIdleAsync() { lock (_lock) return IsIdle || _shutdown.IsCancellationRequested ? Task.CompletedTask : _idle.Task; }

    private void SignalIdle()
    {
        if (!IsIdle) return;
        _idle.TrySetResult();
        _idle = NewSignal();
    }

    /// <summary>Asks running jobs to pause (their part files are kept) and waits for the workers.</summary>
    public async ValueTask DisposeAsync()
    {
        List<CancellationTokenSource> running = [];
        Task[] workers;
        lock (_lock)
        {
            foreach (var e in _running)
            {
                if (e.StopAs != TransferState.Cancelled) e.StopAs = TransferState.Paused;
                running.Add(e.Stop!);
            }
            workers = [.. _workers];
        }
        _shutdown.Cancel();
        foreach (var r in running) try { r.Cancel(); } catch (ObjectDisposedException) { }
        await Task.WhenAll(workers).ConfigureAwait(false);
        lock (_lock) _idle.TrySetResult();   // Jobs that never started stay queued. Do not leave anyone waiting for them.
    }

    // ---- workers

    private void Wake() { _work.TrySetResult(); _work = NewSignal(); }

    private async Task WorkAsync()
    {
        SftpSession? session = null;
        async Task CloseAsync()
        {
            if (session is null) return;
            lock (_lock) _connected--;
            await session.DisposeAsync().ConfigureAwait(false);
            session = null;
        }
        while (!_shutdown.IsCancellationRequested)
        {
            Entry? entry = null;
            Task news;
            TimeSpan wait = Timeout.InfiniteTimeSpan;
            lock (_lock)
            {
                news = _work.Task;
                var now = DateTime.UtcNow;
                foreach (var e in _queued)
                {
                    Looked++;
                    // Two jobs for one file would share a part file and miss each other's result. The second waits, then
                    // finds the finished file and asks. The end of any job wakes the workers.
                    if (IsClaimed(DestinationOf(e.Job), e)) continue;
                    var due = session is null && _offlineUntil > e.NotBefore ? _offlineUntil : e.NotBefore;
                    if (due <= now) { entry = e; break; }
                    if (wait == Timeout.InfiniteTimeSpan || due - now < wait) wait = due - now;
                }
                if (entry is not null)
                {
                    entry.Stop = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                    entry.StopAs = TransferState.Paused;
                    entry.Claim = DestinationOf(entry.Job);
                    _running.Add(entry);
                    Move(entry, TransferState.Running, j => j with { Attempts = j.Attempts + 1, BytesPerSecond = 0, Remaining = null });
                }
            }
            if (entry is null)
            {
                await CloseAsync().ConfigureAwait(false);
                try { await news.WaitAsync(wait, _shutdown.Token).ConfigureAwait(false); }
                catch (Exception e) when (e is TimeoutException or OperationCanceledException) { }
                continue;
            }

            Outcome? outcome = null;
            int logins;
            lock (_lock) logins = _logins;
            Exception? error = null;
            var token = entry.Stop!.Token;
            try
            {
                if (session is null)
                {
                    session = await _connect(token).ConfigureAwait(false);
                    lock (_lock) { _connected++; _logins++; _offlineUntil = default; }
                }
                outcome = await TransferRunner.RunAsync(entry.Job, session, _local, new Hooks(this, entry), token).ConfigureAwait(false);
            }
            catch (Exception e) { error = e; }
            if (outcome is not null && entry.Job.Request.Move) await FinishMoveAsync(entry, outcome, session!).ConfigureAwait(false);
            bool noConnection = session is null, others;
            lock (_lock) others = _connected > (session is null ? 0 : 1) || _logins != logins;   // The server is there, also when that worker has finished meanwhile.
            if (error is not null && !token.IsCancellationRequested) await CloseAsync().ConfigureAwait(false);
            if (Finish(entry, outcome, error, noConnection, others)) return;
        }
        await CloseAsync().ConfigureAwait(false);
    }

    // The last job of a moved folder removes the folders that are empty now.
    private async Task FinishMoveAsync(Entry entry, Outcome outcome, SftpSession session)
    {
        List<TransferJob> folders;
        lock (_lock)
        {
            entry.Finishing = true;
            if (outcome is Outcome.Expanded x)
            {
                if (!_movedFolders.TryGetValue(entry.Job.Root, out var known)) _movedFolders.Add(entry.Job.Root, known = []);
                known.Add(entry.Job);   // Once: a folder that was read is done, and is not read again.
                if (x.Children.Any(c => c.SkipReason is null)) return;
            }
            if (_active.GetValueOrDefault(entry.Job.Root) > _running.Count(e => e.Finishing && e.Job.Root == entry.Job.Root)) return;
            if (!_movedFolders.TryGetValue(entry.Job.Root, out var all)) return;
            folders = [.. all];
        }
        var gone = await TransferRunner.RemoveEmptiedAsync(folders, session, _local).ConfigureAwait(false);
        var ids = gone.Select(g => g.Id).ToHashSet();
        lock (_lock)
            if (_movedFolders.TryGetValue(entry.Job.Root, out var left) && left.RemoveAll(f => ids.Contains(f.Id)) > 0 && left.Count == 0) _movedFolders.Remove(entry.Job.Root);
    }

    /// <returns>True when this worker is one too many for the server and should end.</returns>
    private bool Finish(Entry entry, Outcome? outcome, Exception? error, bool noConnection, bool others)
    {
        bool leave = false;
        lock (_lock)
        {
            bool stopped = entry.Stop!.IsCancellationRequested;
            entry.Stop.Dispose();
            entry.Stop = null;
            entry.Claim = null;
            entry.Finishing = false;
            _running.Remove(entry);
            switch (outcome)
            {
                case Outcome.Done d: Move(entry, TransferState.Done, j => j with { Reason = d.Remark, Arrived = d.Arrived, BytesDone = j.TotalBytes, BytesPerSecond = 0, Remaining = null }); break;
                case Outcome.Skipped s: Move(entry, TransferState.Skipped, j => j with { Reason = s.Reason }); break;
                case Outcome.CancelledByUser: Move(entry, TransferState.Cancelled); break;
                case Outcome.Expanded x:
                    // A cancel that came while the folder was read holds for what was found in it.
                    var state = _answers.TryGetValue((entry.Job.Batch, false), out var all) && all == ConflictAction.Cancel ? TransferState.Cancelled : stopped ? entry.StopAs : TransferState.Queued;
                    foreach (var child in x.Children)
                        Add(new TransferJob(Guid.NewGuid(), child.Request) { Root = entry.Job.Root, Batch = entry.Job.Batch, SourceFolder = child.SourceFolder, State = child.SkipReason is null ? state : TransferState.Skipped, Reason = child.SkipReason });
                    Move(entry, TransferState.Done, j => j with { Reason = x.Remark });
                    break;
                default:
                    if (stopped) Move(entry, entry.StopAs, j => j with { BytesPerSecond = 0, Remaining = null });
                    else if (noConnection && others && _working > 1) Leave();   // Before a retry, or this worker would knock again for each job.
                    else if (IsRetryable(error) && entry.Failures++ < _maxRetries)
                    {
                        entry.NotBefore = DateTime.UtcNow + _retryDelay;
                        if (noConnection && _connected == 0) _offlineUntil = entry.NotBefore;   // Or the next job would knock at once.
                        Move(entry, TransferState.Queued, j => j with { BytesPerSecond = 0, Remaining = null });
                    }
                    else if (noConnection && _running.Count > 0) Leave();
                    else
                    {
                        Move(entry, TransferState.Failed, j => j with { Reason = error!.Message, BytesPerSecond = 0, Remaining = null });
                        // Without a connection the others would fail one after the other, and a refused login repeated for each can lock the account.
                        if (noConnection)
                            foreach (var e in _queued.ToList())
                                Move(e, TransferState.Paused, j => j with { Reason = error!.Message });
                    }
                    break;
            }
            Wake();
            SignalIdle();
        }
        return leave;

        // The server may take no more sessions. Another worker has one, or is about to find out, and can do this job as well.
        void Leave()
        {
            leave = true;
            _working--;
            entry.Failures = 0;   // They were those of the connection, not of the job.
            Move(entry, TransferState.Queued);
        }
    }

    /// <summary>The file a job writes, or null for a folder: two jobs may fill one folder.</summary>
    private static string? DestinationOf(TransferJob job)
    {
        if (job.Request.IsDirectory) return null;
        bool upload = job.Request.Direction == TransferDirection.Upload;
        var path = upload ? job.Request.RemotePath : job.Request.LocalPath;
        if (job.DestinationName is { } name) path = upload ? PosixPath.Join(PosixPath.Parent(path), name) : Path.Combine(Path.GetDirectoryName(path) ?? "", name);
        return Key(job, path);
    }

    private static string Key(TransferJob job, string path) => job.Request.Direction + " " + path;

    // Without case, because names that differ only in case are one file on Windows and on some servers.
    private bool IsClaimed(string? destination, Entry by) =>
        destination is not null && _running.Exists(e => e != by && string.Equals(e.Claim, destination, StringComparison.OrdinalIgnoreCase));

    /// <summary>Network trouble is worth another try. Anything a retry cannot change is not.</summary>
    internal static bool IsRetryable(Exception? error) =>
        error is MacScpException { Kind: ErrorKind.ConnectionFailed or ErrorKind.HandshakeFailed or ErrorKind.Ssh };

    private void Move(Entry e, TransferState to, Func<TransferJob, TransferJob>? change = null)
    {
        if (!e.Job.State.CanMoveTo(to)) { RefusedTransitions++; return; }
        Count(e, false);
        e.Job = (change?.Invoke(e.Job) ?? e.Job) with { State = to };
        Count(e, true);
        Revision++;
        Changed?.Invoke(TransferChange.Changed, e.Job);
    }

    // Takes a job into the lists that go by its state, or out of them.
    private void Count(Entry e, bool add)
    {
        if (e.Job.State == TransferState.Queued) { if (add) _queued.Add(e); else _queued.Remove(e); }
        if (!e.Job.State.IsActive()) return;
        int now = _active.GetValueOrDefault(e.Job.Root) + (add ? 1 : -1);
        if (now == 0) _active.Remove(e.Job.Root); else _active[e.Job.Root] = now;
    }

    private void Update(Entry e, Func<TransferJob, TransferJob> change)
    {
        e.Job = change(e.Job);
        Changed?.Invoke(TransferChange.Changed, e.Job);
    }

    // ---- called by the runner

    private sealed class Hooks(TransferQueue queue, Entry entry) : IJobHooks
    {
        public void SetDestinationName(string name) { lock (queue._lock) { queue.Revision++; queue.Update(entry, j => j with { DestinationName = name }); } }
        public bool TryClaim(string destination)
        {
            lock (queue._lock)
            {
                var key = Key(entry.Job, destination);
                if (queue.IsClaimed(key, entry)) return false;
                entry.Claim = key;
                return true;
            }
        }
        public PartFiles Parts => queue._parts;
        public void Listed(string folder) => queue.Listed?.Invoke(folder);
        public void SetSourceFolder(string folder) { lock (queue._lock) { queue.Revision++; queue.Update(entry, j => j with { SourceFolder = folder }); } }
        public void SetReplaced(FileEntry file) { lock (queue._lock) { queue.Revision++; queue.Update(entry, j => j with { Replaced = file }); } }
        public void SetTotal(long bytes) { lock (queue._lock) queue.Update(entry, j => j with { TotalBytes = bytes }); }
        public void Progress(long done, long total, double speed, TimeSpan? remaining)
        {
            lock (queue._lock)
            {
                if (done > entry.Furthest) (entry.Furthest, entry.Failures) = (done, 0);
                queue.Update(entry, j => j with { BytesDone = done, TotalBytes = total, BytesPerSecond = speed, Remaining = remaining });
            }
        }

        public async Task<ConflictDecision> DecideAsync(ConflictInfo info, CancellationToken ct)
        {
            if (Known() is { } known) return known;
            if (queue._resolver is null) return new(ConflictAction.Skip);   // Nobody to ask: never overwrite on our own.
            await queue._prompt.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Another job may have been answered "apply to all" while this one waited its turn.
                if (Known() is { } since) return since;
                lock (queue._lock) queue.Move(entry, TransferState.WaitingForDecision);
                ConflictDecision decision;
                try { decision = await queue._resolver.ResolveAsync(info, ct).ConfigureAwait(false); }
                finally { lock (queue._lock) queue.Move(entry, TransferState.Running); }
                if (decision.Action == ConflictAction.Overwrite) (entry.Replace, entry.ReplaceLink) = (new(info.DestinationSize, info.DestinationModified), info.DestinationIsLink);
                if (decision.ApplyToAll)
                {
                    List<Guid> rest = [];
                    lock (queue._lock)
                    {
                        queue._answers[(entry.Job.Batch, info.DestinationIsLink)] = decision.Action;
                        if (decision.Action == ConflictAction.Cancel) queue._answers[(entry.Job.Batch, !info.DestinationIsLink)] = decision.Action;
                        if (decision.Action == ConflictAction.Cancel)
                            rest = [.. queue._entries.Where(e => e != entry && e.Job.Batch == entry.Job.Batch && (e.Job.State.IsActive() || e.Job.State == TransferState.Paused)).Select(e => e.Job.Id)];
                    }
                    foreach (var id in rest) queue.Cancel(id);
                }
                return decision;
            }
            finally { queue._prompt.Release(); }

            // A file that was agreed to before is no question, so an answer for "the rest" does not mean it. Only a cancel means everything.
            ConflictDecision? Known() => FromPolicy(info) is var policy && policy?.Action != ConflictAction.Cancel && entry.Replace == new FileStamp(info.DestinationSize, info.DestinationModified) && entry.ReplaceLink == info.DestinationIsLink
                ? new(ConflictAction.Overwrite) : policy;
        }

        private ConflictDecision? FromPolicy(ConflictInfo info)
        {
            lock (queue._lock)
                if (queue._answers.TryGetValue((entry.Job.Batch, info.DestinationIsLink), out var action)) return new(action);
            return queue.Policy switch
            {
                ConflictPolicy.Overwrite => new(ConflictAction.Overwrite),
                ConflictPolicy.Skip => new(ConflictAction.Skip),
                ConflictPolicy.KeepBoth => new(ConflictAction.KeepBoth),
                _ => null,
            };
        }
    }
}
