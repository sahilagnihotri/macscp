using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using MacSCP.Core.Files;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Models;

public sealed class TransferRow(TransferJob job) : Observable
{
    public TransferJob Job { get; private set; } = job;
    public string Name => Job.Name;
    public bool IsUpload => Job.Request.Direction == TransferDirection.Upload;
    public string Direction => IsUpload ? "Upload" : "Download";
    public string Target
    {
        get
        {
            var path = IsUpload ? Job.Request.RemotePath : Job.Request.LocalPath;
            if (Job.DestinationName is not { } name) return path;
            return IsUpload ? PosixPath.Join(PosixPath.Parent(path), name) : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path) ?? "", name);
        }
    }
    public double Percent => Job.Fraction * 100;
    public bool ShowsProgress => !Job.Request.IsDirectory && Job.State is TransferState.Running or TransferState.Paused;
    public string Size => Job.TotalBytes > 0 ? Format.Size(Job.TotalBytes) : "";
    public string Speed => Job is { State: TransferState.Running, BytesPerSecond: > 0 } ? Format.Size(Job.BytesPerSecond) + "/s" : "";
    public string Remaining => Job is { State: TransferState.Running, Remaining: { } r } ? Format.Duration(r) : "";
    public string State => Job.State switch
    {
        TransferState.Queued => Job.Attempts > 0 ? "Trying again soon" : "Waiting",
        TransferState.Running => Job.Request.IsDirectory ? "Reading folder" : $"{Math.Floor(Percent):0}%",
        TransferState.WaitingForDecision => "Waiting for your answer",
        TransferState.Paused => (IsOldMove ? "Move paused" : "Paused") + $" at {Math.Floor(Percent):0}%" + (Job.IsLeftOver ? LeftOver : "") + (Job.Reason is { } why ? ": " + why : ""),
        TransferState.Done => Job.Reason is { } note ? "Done, " + note : "Done",
        TransferState.Skipped => "Skipped: " + Job.Reason,
        TransferState.Cancelled => "Cancelled",
        _ => "Failed: " + Job.Reason,
    };
    // Nobody may remember after days that it was a move. The word comes first, because the column cuts the rest.
    private bool IsOldMove => Job.IsLeftOver && Job.Request.Move;
    private string LeftOver => " since last time" + (IsOldMove ? ". Going on deletes the original after the copy" : "");
    public bool IsProblem => Job.State is TransferState.Failed or TransferState.Skipped || Job is { State: TransferState.Done or TransferState.Paused, Reason: not null };
    /// <summary>What screen readers say.</summary>
    public string Spoken => $"{Direction} {Name}, {State}";
    public override string ToString() => Spoken;

    public void Update(TransferJob job) { Job = job; Raise(""); }
}

/// <summary>
/// The queue as a list on screen. The queue reports from its workers, while it holds its lock. Here the news is only
/// put aside, and one posted call on the UI thread takes in everything that has arrived by then.
/// </summary>
public sealed class TransfersModel(SynchronizationContext ui) : Observable
{
    private readonly ConcurrentQueue<(TransferQueue Queue, TransferChange Change, TransferJob Job)> _news = new();
    private readonly Dictionary<Guid, TransferRow> _rows = [];
    // Counted as the news comes in, so that each piece of news costs the same in a long list as in a short one.
    private readonly int[] _count = new int[Enum.GetValues<TransferState>().Length];
    private readonly HashSet<TransferRow> _running = [];
    private int _posted;
    private Action<TransferChange, TransferJob>? _handler;

    public TransferQueue? Queue { get; private set; }
    public ObservableCollection<TransferRow> Rows { get; } = [];
    public string Summary { get; private set => Set(ref field, value); } = "No transfers";
    public bool HasFinished => Count(TransferState.Done) + Count(TransferState.Skipped) + Count(TransferState.Cancelled) > 0;
    /// <summary>Leaving would interrupt something. What an earlier run left and nobody has touched does not count: it is kept once more.</summary>
    public bool IsUnfinished => Queue?.Snapshot().Any(j => j.State.IsActive() || j is { State: TransferState.Paused, IsLeftOver: false }) == true;
    /// <summary>What a tab in the background shows: "2 running", or nothing.</summary>
    public string Short { get; private set => Set(ref field, value); } = "";
    /// <summary>A job reached its end, or was paused and goes no further by itself. Raised on the UI thread.</summary>
    public event Action<TransferJob>? Ended;

    public void Attach(TransferQueue? queue)
    {
        if (Queue is not null) Queue.Changed -= _handler;
        Queue = queue;
        _rows.Clear(); Rows.Clear(); _running.Clear(); Array.Clear(_count);
        ShowSummary();
        if (queue is null) return;
        queue.Changed += _handler = (change, job) =>
        {
            _news.Enqueue((queue, change, job));
            if (Interlocked.Exchange(ref _posted, 1) == 0) ui.Post(_ => TakeIn(), null);
        };
    }

    /// <summary>Queues what the user picked. Links are looked up first, so with one among them everything starts a moment later.</summary>
    /// <param name="folder">Where the folder around the sources was when it was listed, without links. Null when nobody knows.</param>
    /// <param name="check">Whether the other files have to come from that folder too. Links always do.</param>
    /// <returns>False when nothing was picked or the queue has ended.</returns>
    public bool Add(TransferQueue queue, IFileSource source, IEnumerable<(TransferRequest Request, bool IsLink)> picked, string? folder, bool check)
    {
        var all = picked.ToList();
        if (!all.Exists(p => p.IsLink)) return queue.Enqueue(all.Select(p => p.Request), check ? folder : null).Count > 0;
        _ = FollowAsync();
        return true;

        async Task FollowAsync()
        {
            var ready = new List<PickedTransfer>();
            foreach (var (request, isLink) in all) ready.Add(isLink ? await PickedLink.FollowAsync(request, source, folder) : new(request, check ? folder : null));
            queue.Enqueue(ready);   // All at once, because "the same for the rest" means them all.
        }
    }

    private void TakeIn()
    {
        Volatile.Write(ref _posted, 0);
        // Only the last state of each job is worth drawing, but no end may be missed.
        var latest = new Dictionary<Guid, TransferJob>();
        var ended = new List<TransferJob>();
        var removed = new HashSet<TransferRow>();
        while (_news.TryDequeue(out var n))
        {
            if (n.Queue != Queue) continue;
            switch (n.Change)
            {
                case TransferChange.Added: Rows.Add(_rows[n.Job.Id] = new(n.Job)); Tally(_rows[n.Job.Id], 1); break;
                case TransferChange.Removed: latest.Remove(n.Job.Id); if (_rows.Remove(n.Job.Id, out var row)) { Tally(row, -1); removed.Add(row); } break;
                default:
                    latest[n.Job.Id] = n.Job;
                    if (!n.Job.State.IsActive()) ended.Add(n.Job);
                    break;
            }
        }
        // From the end, where they are found and taken out at once. Looking for each from the start takes seconds when thousands go.
        for (int i = Rows.Count - 1; i >= 0 && removed.Count > 0; i--) if (removed.Remove(Rows[i])) Rows.RemoveAt(i);
        foreach (var (id, job) in latest) if (_rows.TryGetValue(id, out var row)) { Tally(row, -1); row.Update(job); Tally(row, 1); }
        ShowSummary();
        foreach (var job in ended) Ended?.Invoke(job);
    }

    private int Count(TransferState state) => _count[(int)state];

    private void Tally(TransferRow row, int by)
    {
        _count[(int)row.Job.State] += by;
        if (row.Job.State is not (TransferState.Running or TransferState.WaitingForDecision)) return;
        if (by > 0) _running.Add(row); else _running.Remove(row);
    }

    private void ShowSummary()
    {
        int running = _running.Count, waiting = Count(TransferState.Queued), failed = Count(TransferState.Failed), paused = Count(TransferState.Paused);
        double speed = _running.Sum(r => r.Job.BytesPerSecond);
        var parts = new List<string>();
        if (running > 0) parts.Add($"{running} running" + (speed > 0 ? $" at {Format.Size(speed)}/s" : ""));
        if (waiting > 0) parts.Add($"{waiting:N0} waiting");
        if (paused > 0) parts.Add($"{paused:N0} paused");
        if (failed > 0) parts.Add($"{failed:N0} failed");
        Summary = parts.Count > 0 ? string.Join(", ", parts) : Rows.Count == 0 ? "No transfers" : "All transfers finished";
        Short = running > 0 || waiting > 0 ? $"{running + waiting:N0} to go" : failed > 0 ? $"{failed:N0} failed" : "";
        Raise(nameof(HasFinished));
    }

    public void Pause(IEnumerable<TransferRow> rows) { foreach (var r in rows.ToList()) Queue?.Pause(r.Job.Id); }
    public void Cancel(IEnumerable<TransferRow> rows) { foreach (var r in rows.ToList()) Queue?.Cancel(r.Job.Id); }
    /// <summary>Goes on with paused jobs and starts failed or cancelled ones again.</summary>
    public void Continue(IEnumerable<TransferRow> rows) { foreach (var r in rows.ToList()) { Queue?.Resume(r.Job.Id); Queue?.Retry(r.Job.Id); } }
    public void ClearFinished()
    {
        foreach (var r in Rows.Where(r => r.Job.State is TransferState.Cancelled).ToList()) Queue?.Remove(r.Job.Id);
        Queue?.ClearFinished();
    }
}
