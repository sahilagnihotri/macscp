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
        TransferState.Paused => $"Paused at {Math.Floor(Percent):0}%" + (Job.Reason is { } why ? ": " + why : ""),
        TransferState.Done => Job.Reason is { } note ? "Done, " + note : "Done",
        TransferState.Skipped => "Skipped: " + Job.Reason,
        TransferState.Cancelled => "Cancelled",
        _ => "Failed: " + Job.Reason,
    };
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
    private int _posted;
    private Action<TransferChange, TransferJob>? _handler;

    public TransferQueue? Queue { get; private set; }
    public ObservableCollection<TransferRow> Rows { get; } = [];
    public string Summary { get; private set => Set(ref field, value); } = "No transfers";
    public bool HasFinished => Rows.Any(r => r.Job.State is TransferState.Done or TransferState.Skipped or TransferState.Cancelled);
    public bool IsUnfinished => Queue?.Snapshot().Any(j => j.State.IsActive() || j.State == TransferState.Paused) == true;
    /// <summary>What a tab in the background shows: "2 running", or nothing.</summary>
    public string Short { get; private set => Set(ref field, value); } = "";
    /// <summary>A job reached its end, or was paused and goes no further by itself. Raised on the UI thread.</summary>
    public event Action<TransferJob>? Ended;

    public void Attach(TransferQueue? queue)
    {
        if (Queue is not null) Queue.Changed -= _handler;
        Queue = queue;
        _rows.Clear(); Rows.Clear();
        ShowSummary();
        if (queue is null) return;
        queue.Changed += _handler = (change, job) =>
        {
            _news.Enqueue((queue, change, job));
            if (Interlocked.Exchange(ref _posted, 1) == 0) ui.Post(_ => TakeIn(), null);
        };
    }

    private void TakeIn()
    {
        Volatile.Write(ref _posted, 0);
        // Only the last state of each job is worth drawing, but no end may be missed.
        var latest = new Dictionary<Guid, TransferJob>();
        var ended = new List<TransferJob>();
        while (_news.TryDequeue(out var n))
        {
            if (n.Queue != Queue) continue;
            switch (n.Change)
            {
                case TransferChange.Added: Rows.Add(_rows[n.Job.Id] = new(n.Job)); break;
                case TransferChange.Removed: latest.Remove(n.Job.Id); if (_rows.Remove(n.Job.Id, out var row)) Rows.Remove(row); break;
                default:
                    latest[n.Job.Id] = n.Job;
                    if (!n.Job.State.IsActive()) ended.Add(n.Job);
                    break;
            }
        }
        foreach (var (id, job) in latest) if (_rows.TryGetValue(id, out var row)) row.Update(job);
        ShowSummary();
        foreach (var job in ended) Ended?.Invoke(job);
    }

    private void ShowSummary()
    {
        int running = 0, waiting = 0, failed = 0, paused = 0;
        double speed = 0;
        foreach (var r in Rows)
        {
            switch (r.Job.State)
            {
                case TransferState.Running or TransferState.WaitingForDecision: running++; speed += r.Job.BytesPerSecond; break;
                case TransferState.Queued: waiting++; break;
                case TransferState.Failed: failed++; break;
                case TransferState.Paused: paused++; break;
            }
        }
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
