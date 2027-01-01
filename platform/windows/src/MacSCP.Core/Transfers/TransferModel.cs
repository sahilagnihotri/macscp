using MacSCP.Core.Sftp;

namespace MacSCP.Core.Transfers;

public enum TransferDirection { Upload, Download }

public enum TransferState
{
    Queued, Running,
    /// <summary>The user has to choose what to do about a name that is taken.</summary>
    WaitingForDecision,
    /// <summary>Stopped by the user. The part file is kept, so resuming continues where it stopped.</summary>
    Paused,
    Done, Skipped, Cancelled, Failed,
}

public static class TransferStates
{
    private static readonly Dictionary<TransferState, TransferState[]> Allowed = new()
    {
        [TransferState.Queued] = [TransferState.Running, TransferState.Paused, TransferState.Cancelled],
        // Back to queued is the automatic retry after a network error.
        [TransferState.Running] = [TransferState.Queued, TransferState.WaitingForDecision, TransferState.Paused, TransferState.Done, TransferState.Skipped, TransferState.Cancelled, TransferState.Failed],
        [TransferState.WaitingForDecision] = [TransferState.Running, TransferState.Skipped, TransferState.Cancelled],
        [TransferState.Paused] = [TransferState.Queued, TransferState.Cancelled],
        [TransferState.Failed] = [TransferState.Queued, TransferState.Cancelled],
        [TransferState.Cancelled] = [TransferState.Queued],
        [TransferState.Done] = [],
        [TransferState.Skipped] = [],
    };

    public static bool CanMoveTo(this TransferState from, TransferState to) => Allowed[from].Contains(to);
    public static bool IsActive(this TransferState s) => s is TransferState.Queued or TransferState.Running or TransferState.WaitingForDecision;
}

/// <param name="Move">Delete the original once it has arrived. An original that was skipped, failed or changed meanwhile is kept.</param>
/// <param name="Replaces">The file at the destination that may be replaced without a question. When it has another size or time by then, the usual question comes.</param>
/// <param name="TargetFolder">Where the folder around the destination really was when the user saw it. When the path leads elsewhere by then, nothing is written.</param>
/// <param name="Like">The file that was at the destination when it was opened. When it has gone by then, the new one still gets its rights and owner.</param>
public sealed record TransferRequest(TransferDirection Direction, string LocalPath, string RemotePath, bool IsDirectory = false, bool Move = false, FileStamp? Replaces = null, string? TargetFolder = null, Files.FileEntry? Like = null);

/// <summary>What tells whether a file is still the one somebody looked at.</summary>
public sealed record FileStamp(long Size, DateTimeOffset Modified)
{
    public static FileStamp Of(Files.FileEntry e) => new(e.Size, e.Modified);
}

/// <summary>An unchanging picture of one job. The queue publishes a new one for every change.</summary>
public sealed record TransferJob(Guid Id, TransferRequest Request)
{
    public TransferState State { get; init; }
    /// <summary>The job the user asked for. Everything found inside a folder has the same one.</summary>
    public Guid Root { get; init; } = Id;
    /// <summary>What was queued together. "Do the same for all" covers this much and no more.</summary>
    internal Guid Batch { get; init; }
    /// <summary>Where the folder around the source really was when it was read. Null for a plain download, and for picked files until the job starts, unless the caller knew it.</summary>
    internal string? SourceFolder { get; init; }
    /// <summary>What was at the destination. An attempt that ended between taking it away and putting the new one there leaves nothing to look at.</summary>
    internal Files.FileEntry? Replaced { get; init; }
    /// <summary>What an upload that had a file to replace left on the server. Null when it cannot be told.</summary>
    public FileStamp? Arrived { get; init; }
    /// <summary>Why the job was skipped or failed, or a remark about a finished one.</summary>
    public string? Reason { get; init; }
    public long TotalBytes { get; init; }
    public long BytesDone { get; init; }
    public double BytesPerSecond { get; init; }
    public TimeSpan? Remaining { get; init; }
    /// <summary>How many times the job was started, automatic retries included.</summary>
    public int Attempts { get; init; }
    /// <summary>It comes from an earlier run of the app and nobody has started it since.</summary>
    public bool IsLeftOver { get; init; }
    /// <summary>Set when "keep both" renamed the destination.</summary>
    public string? DestinationName { get; init; }

    public string Name => Request.Direction == TransferDirection.Upload ? Path.GetFileName(Request.LocalPath) : Files.PosixPath.LastComponent(Request.RemotePath);
    public double Fraction => TotalBytes > 0 ? Math.Min(1, (double)BytesDone / TotalBytes) : State == TransferState.Done ? 1 : 0;
}

/// <param name="DestinationIsLink">Replacing it puts the file or folder in place of the link. What the link points at is not touched.</param>
/// <param name="SourceIsFolder">A folder is only asked about when a link is in its way. Its size is not known.</param>
public sealed record ConflictInfo(string Name, TransferDirection Direction, long SourceSize, DateTimeOffset SourceModified, long DestinationSize, DateTimeOffset DestinationModified, bool DestinationIsLink = false, bool SourceIsFolder = false);
public enum ConflictAction { Overwrite, Skip, KeepBoth, Cancel }
/// <param name="ApplyToAll">Use the same action for every later clash among the files that were queued together with this one. An answer about a file does not count for links, and the other way round. Only Cancel means everything.</param>
public sealed record ConflictDecision(ConflictAction Action, bool ApplyToAll = false);
public enum ConflictPolicy { Ask, Overwrite, Skip, KeepBoth }

/// <summary>Asked one question at a time, when the policy is Ask.</summary>
public interface IConflictResolver
{
    Task<ConflictDecision> ResolveAsync(ConflictInfo info, CancellationToken ct);
}

public enum TransferChange { Added, Changed, Removed }

/// <summary>Opens a connected session. Each worker owns one, and disposes it.</summary>
public delegate Task<SftpSession> SessionFactory(CancellationToken ct);
