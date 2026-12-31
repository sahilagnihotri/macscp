using MacSCP.Core.Files;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Transfers;

/// <summary>
/// The transfer queue and its workers. Each worker owns one session and runs one job at a time. Sessions are
/// closed when there is nothing to do. All state is guarded by one lock, and <see cref="Changed"/> is raised
/// while it is held: handlers must only hand the news on (post to the UI), never call back or block.
/// </summary>
public sealed class TransferQueue : IAsyncDisposable
{
    private sealed class Entry(TransferJob job)
    {
        public TransferJob Job = job;
        public CancellationTokenSource? Stop;
        public TransferState StopAs;          // Paused or Cancelled, once a stop was asked for.
        public DateTime NotBefore;
        public bool Finishing;               // Its work is done, only the bookkeeping is left.
        public string? Claim;                // The destination file, while the job runs.
    }

    private readonly Lock _lock = new();
    private readonly SessionFactory _connect;
    private readonly IConflictResolver? _resolver;
    private readonly int _maxRetries;
    private readonly TimeSpan _retryDelay;
    private readonly LocalSource _local;
    private readonly List<Entry> _entries = [];
    private readonly List<TransferJob> _movedFolders = [];   // Source folders to remove once they are empty.
    private readonly SemaphoreSlim _prompt = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly List<Task> _workers = [];
    private readonly int _maxConcurrent;
    private TaskCompletionSource _work = NewSignal(), _idle = NewSignal();
    private readonly Dictionary<Guid, ConflictAction> _answers = [];   // "Do the same for all", per batch.
    private ConflictPolicy _policy;

    public event Action<TransferChange, TransferJob>? Changed;
    /// <summary>State changes the state machine refused. Always zero unless there is a bug.</summary>
    public int RefusedTransitions { get; private set; }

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
    public bool IsIdle { get { lock (_lock) return !_entries.Exists(e => e.Job.State.IsActive()); } }
    private Entry? Get(Guid id) => _entries.Find(e => e.Job.Id == id);

    // ---- user actions

    public IReadOnlyList<Guid> Enqueue(params IEnumerable<TransferRequest> requests) => Enqueue(requests, null);

    /// <param name="sourceFolder">Where the folder around the sources really was when the user picked them. If it is elsewhere by the time a job starts, the job fails.</param>
    public IReadOnlyList<Guid> Enqueue(IEnumerable<TransferRequest> requests, string? sourceFolder)
    {
        lock (_lock)
        {
            if (_shutdown.IsCancellationRequested) return [];
            var batch = Guid.NewGuid();
            var added = requests.Select(r => Add(new TransferJob(Guid.NewGuid(), r) { Batch = batch, SourceFolder = sourceFolder })).ToList();
            while (_workers.Count < _maxConcurrent) _workers.Add(Task.Run(WorkAsync));
            Wake();
            return added;
        }
    }

    private Guid Add(TransferJob job)
    {
        _entries.Add(new(job));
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
            e.NotBefore = default;
            Move(e, TransferState.Queued, j => j with { Attempts = 0, Reason = null, BytesPerSecond = 0, Remaining = null });
            Wake();
        }
    }

    /// <summary>Removes a job that is not queued or running from the list. False when it is still active.</summary>
    public bool Remove(Guid id)
    {
        lock (_lock)
        {
            if (Get(id) is not { } e || e.Job.State.IsActive()) return false;
            _entries.Remove(e);
            Changed?.Invoke(TransferChange.Removed, e.Job);
            return true;
        }
    }

    public void ClearFinished()
    {
        foreach (var job in Snapshot().Where(j => j.State is TransferState.Done or TransferState.Skipped)) Remove(job.Id);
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
            foreach (var e in _entries.Where(e => e.Stop is not null))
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
        while (!_shutdown.IsCancellationRequested)
        {
            Entry? entry = null;
            Task news;
            TimeSpan wait = Timeout.InfiniteTimeSpan;
            lock (_lock)
            {
                news = _work.Task;
                var now = DateTime.UtcNow;
                foreach (var e in _entries.Where(e => e.Job.State == TransferState.Queued))
                {
                    // Two jobs for one file would share a part file and miss each other's result. The second waits, then
                    // finds the finished file and asks. The end of any job wakes the workers.
                    if (IsClaimed(DestinationOf(e.Job), e)) continue;
                    if (e.NotBefore <= now) { entry = e; break; }
                    if (wait == Timeout.InfiniteTimeSpan || e.NotBefore - now < wait) wait = e.NotBefore - now;
                }
                if (entry is not null)
                {
                    entry.Stop = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                    entry.StopAs = TransferState.Paused;
                    entry.Claim = DestinationOf(entry.Job);
                    Move(entry, TransferState.Running, j => j with { Attempts = j.Attempts + 1, BytesPerSecond = 0, Remaining = null });
                }
            }
            if (entry is null)
            {
                if (session is not null) { await session.DisposeAsync().ConfigureAwait(false); session = null; }
                try { await news.WaitAsync(wait, _shutdown.Token).ConfigureAwait(false); }
                catch (Exception e) when (e is TimeoutException or OperationCanceledException) { }
                continue;
            }

            Outcome? outcome = null;
            Exception? error = null;
            var token = entry.Stop!.Token;
            try
            {
                session ??= await _connect(token).ConfigureAwait(false);
                outcome = await TransferRunner.RunAsync(entry.Job, session, _local, new Hooks(this, entry), token).ConfigureAwait(false);
            }
            catch (Exception e) { error = e; }
            if (outcome is not null && entry.Job.Request.Move) await FinishMoveAsync(entry, outcome, session!).ConfigureAwait(false);
            if (error is not null && session is not null && !token.IsCancellationRequested) { await session.DisposeAsync().ConfigureAwait(false); session = null; }
            Finish(entry, outcome, error);
        }
        if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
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
                if (!_movedFolders.Exists(f => f.Id == entry.Job.Id)) _movedFolders.Add(entry.Job);
                if (x.Children.Any(c => c.SkipReason is null)) return;
            }
            if (_entries.Exists(e => e.Job.Root == entry.Job.Root && e.Job.State.IsActive() && !e.Finishing)) return;
            folders = [.. _movedFolders.Where(f => f.Root == entry.Job.Root)];
        }
        var gone = await TransferRunner.RemoveEmptiedAsync(folders, session, _local).ConfigureAwait(false);
        lock (_lock) _movedFolders.RemoveAll(f => gone.Exists(g => g.Id == f.Id));
    }

    private void Finish(Entry entry, Outcome? outcome, Exception? error)
    {
        lock (_lock)
        {
            bool stopped = entry.Stop!.IsCancellationRequested;
            entry.Stop.Dispose();
            entry.Stop = null;
            entry.Claim = null;
            entry.Finishing = false;
            switch (outcome)
            {
                case Outcome.Done d: Move(entry, TransferState.Done, j => j with { Reason = d.Remark, BytesDone = j.TotalBytes, BytesPerSecond = 0, Remaining = null }); break;
                case Outcome.Skipped s: Move(entry, TransferState.Skipped, j => j with { Reason = s.Reason }); break;
                case Outcome.CancelledByUser: Move(entry, TransferState.Cancelled); break;
                case Outcome.Expanded x:
                    foreach (var child in x.Children)
                        Add(new TransferJob(Guid.NewGuid(), child.Request) { Root = entry.Job.Root, Batch = entry.Job.Batch, SourceFolder = child.SourceFolder, State = child.SkipReason is null ? TransferState.Queued : TransferState.Skipped, Reason = child.SkipReason });
                    Move(entry, TransferState.Done);
                    break;
                default:
                    if (stopped) Move(entry, entry.StopAs, j => j with { BytesPerSecond = 0, Remaining = null });
                    else if (IsRetryable(error) && entry.Job.Attempts <= _maxRetries)
                    {
                        entry.NotBefore = DateTime.UtcNow + _retryDelay;
                        Move(entry, TransferState.Queued, j => j with { BytesPerSecond = 0, Remaining = null });
                    }
                    else Move(entry, TransferState.Failed, j => j with { Reason = error!.Message, BytesPerSecond = 0, Remaining = null });
                    break;
            }
            Wake();
            SignalIdle();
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
        destination is not null && _entries.Exists(e => e != by && string.Equals(e.Claim, destination, StringComparison.OrdinalIgnoreCase));

    /// <summary>Network trouble is worth another try. Anything a retry cannot change is not.</summary>
    internal static bool IsRetryable(Exception? error) =>
        error is MacScpException { Kind: ErrorKind.ConnectionFailed or ErrorKind.HandshakeFailed or ErrorKind.Ssh };

    private void Move(Entry e, TransferState to, Func<TransferJob, TransferJob>? change = null)
    {
        if (!e.Job.State.CanMoveTo(to)) { RefusedTransitions++; return; }
        Update(e, j => (change?.Invoke(j) ?? j) with { State = to });
    }

    private void Update(Entry e, Func<TransferJob, TransferJob> change)
    {
        e.Job = change(e.Job);
        Changed?.Invoke(TransferChange.Changed, e.Job);
    }

    // ---- called by the runner

    private sealed class Hooks(TransferQueue queue, Entry entry) : IJobHooks
    {
        public void SetDestinationName(string name) { lock (queue._lock) queue.Update(entry, j => j with { DestinationName = name }); }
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
        public void SetSourceFolder(string folder) { lock (queue._lock) queue.Update(entry, j => j with { SourceFolder = folder }); }
        public void SetTotal(long bytes) { lock (queue._lock) queue.Update(entry, j => j with { TotalBytes = bytes }); }
        public void Progress(long done, long total, double speed, TimeSpan? remaining)
        {
            lock (queue._lock) queue.Update(entry, j => j with { BytesDone = done, TotalBytes = total, BytesPerSecond = speed, Remaining = remaining });
        }

        public async Task<ConflictDecision> DecideAsync(ConflictInfo info, CancellationToken ct)
        {
            if (FromPolicy() is { } known) return known;
            if (queue._resolver is null) return new(ConflictAction.Skip);   // Nobody to ask: never overwrite on our own.
            await queue._prompt.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Another job may have been answered "apply to all" while this one waited its turn.
                if (FromPolicy() is { } since) return since;
                lock (queue._lock) queue.Move(entry, TransferState.WaitingForDecision);
                ConflictDecision decision;
                try { decision = await queue._resolver.ResolveAsync(info, ct).ConfigureAwait(false); }
                finally { lock (queue._lock) queue.Move(entry, TransferState.Running); }
                if (decision.ApplyToAll && decision.Action != ConflictAction.Cancel)
                    lock (queue._lock) queue._answers[entry.Job.Batch] = decision.Action;
                return decision;
            }
            finally { queue._prompt.Release(); }
        }

        private ConflictDecision? FromPolicy()
        {
            lock (queue._lock)
                if (queue._answers.TryGetValue(entry.Job.Batch, out var action)) return new(action);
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
