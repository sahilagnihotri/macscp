using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Transfers;

internal sealed record ChildPlan(TransferRequest Request, string? SkipReason);

internal abstract record Outcome
{
    public sealed record Done(string? Remark = null) : Outcome;
    public sealed record Skipped(string Reason) : Outcome;
    public sealed record CancelledByUser : Outcome;
    public sealed record Expanded(IReadOnlyList<ChildPlan> Children) : Outcome;
}

/// <summary>What the runner may call back into while a job runs.</summary>
internal interface IJobHooks
{
    Task<ConflictDecision> DecideAsync(ConflictInfo info, CancellationToken ct);
    void SetDestinationName(string name);
    /// <summary>Reserves a destination for this job. False when another running job is writing there.</summary>
    bool TryClaim(string destination);
    void SetTotal(long bytes);
    void Progress(long done, long total, double speed, TimeSpan? remaining);
}

/// <summary>Runs one job on one session. Keeps no state.</summary>
internal static class TransferRunner
{
    internal const int PartIdLength = 12;

    /// <summary>For a queue that is not meant to move files.</summary>
    internal sealed class NoRemover : ILocalRemover
    {
        public void RemoveFile(string path) => throw new InvalidOperationException("This queue must not delete " + path);
        public void RemoveTree(string path) => throw new InvalidOperationException("A transfer must not delete " + path);
    }

    public static Task<Outcome> RunAsync(TransferJob job, SftpSession session, LocalSource local, IJobHooks hooks, CancellationToken ct) =>
        job.Request.IsDirectory ? ExpandAsync(job, session, local, ct) : TransferFileAsync(job, session, local, hooks, ct);

    private static (IFileSource Source, string From, IFileSource Target, string To) Sides(TransferJob job, SftpSession session, LocalSource local)
    {
        var remote = new RemoteSource(session, "");
        var r = job.Request;
        return r.Direction == TransferDirection.Upload ? (local, r.LocalPath, remote, r.RemotePath) : (remote, r.RemotePath, local, r.LocalPath);
    }

    private static async Task<Outcome> TransferFileAsync(TransferJob job, SftpSession session, LocalSource local, IJobHooks hooks, CancellationToken ct)
    {
        var (source, from, target, to) = Sides(job, session, local);
        if (job.DestinationName is { } renamed) to = target.Join(target.Parent(to), renamed);
        RefuseBadLocalName(job, to);

        var src = await source.FindAsync(from, ct).ConfigureAwait(false) ?? throw MacScpException.NoSuchFile(from);
        if (src.Kind != FileKind.File)
            throw MacScpException.Local(src.Kind == FileKind.Symlink ? $"{from} is a link, which is not followed" : $"{from} is not a regular file");

        bool overwrite = false;
        if (await target.FindAsync(to, ct).ConfigureAwait(false) is { } existing)
        {
            if (existing.IsDirectory) throw MacScpException.AlreadyExists(to);
            var decision = await hooks.DecideAsync(new(target.LastComponent(to), job.Request.Direction, src.Size, src.Modified, existing.Size, existing.Modified), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            switch (decision.Action)
            {
                case ConflictAction.Skip: return new Outcome.Skipped("already exists");
                case ConflictAction.Cancel: return new Outcome.CancelledByUser();
                case ConflictAction.Overwrite: overwrite = true; break;
                case ConflictAction.KeepBoth:
                    var folder = target.Parent(to);
                    var name = await ConflictNaming.UniqueNameAsync(target.LastComponent(to),
                        async n => await target.FindAsync(target.Join(folder, n), ct).ConfigureAwait(false) is not null || !hooks.TryClaim(target.Join(folder, n))).ConfigureAwait(false);
                    to = target.Join(folder, name);
                    RefuseBadLocalName(job, to);
                    hooks.SetDestinationName(name);
                    break;
            }
        }

        // The name of the part file says which source it came from: server, path, size and time. So another file, or a
        // changed one, never continues it. SFTP times are whole seconds: a change on the server within the same
        // second that keeps the size goes unnoticed. DEFER(M2-resume-integrity)
        var server = session.Settings;
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\0', server.Username, server.Host, server.Port, job.Request.Direction, from, src.Size, src.Modified.UtcTicks))))[..PartIdLength];
        bool resume = await target.FindAsync(SftpSession.PartPath(to, id), ct).ConfigureAwait(false) is { Kind: FileKind.File };

        hooks.SetTotal(src.Size);
        var meter = new SpeedMeter();
        double last = double.NegativeInfinity;
        void Report(long done, long total)
        {
            double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            meter.Record(done, now);
            if (now - last < 0.1 && done < total) return;
            last = now;
            hooks.Progress(done, total, meter.BytesPerSecond(now), meter.Remaining(Math.Max(0, total - done), now));
        }
        await (job.Request.Direction == TransferDirection.Upload ? session.UploadAsync(from, to, resume, overwrite, id, Report, ct)
                                                                 : session.DownloadAsync(from, to, resume, overwrite, id, Report, ct)).ConfigureAwait(false);
        return new Outcome.Done(job.Request.Move ? await RemoveOriginalAsync(source, from, src).ConfigureAwait(false) : null);
    }

    // Not cancellable: the copy is complete, so the job is done whatever happens to the original.
    private static async Task<string?> RemoveOriginalAsync(IFileSource source, string path, FileEntry copied)
    {
        try
        {
            var now = await source.FindAsync(path).ConfigureAwait(false);
            if (now is null || now.Kind != FileKind.File || now.Size != copied.Size || now.Modified != copied.Modified) return "copied, original kept because it changed meanwhile";
            await source.RemoveFileAsync(path).ConfigureAwait(false);
            return null;
        }
        catch (MacScpException e) { return "copied, but the original is still there: " + e.Message; }
    }

    /// <summary>After a move: removes the source folders, deepest first. One that still has something in it stays.</summary>
    public static async Task<List<TransferJob>> RemoveEmptiedAsync(IReadOnlyList<TransferJob> folders, SftpSession session, LocalSource local)
    {
        var gone = new List<TransferJob>();
        foreach (var job in folders.OrderByDescending(f => f.Request.LocalPath.Length))
        {
            var (source, from, _, _) = Sides(job, session, local);
            try { await source.RemoveEmptyFolderAsync(from).ConfigureAwait(false); gone.Add(job); }
            catch (MacScpException e) { if (e.Kind == ErrorKind.NoSuchFile) gone.Add(job); }
        }
        return gone;
    }

    /// <summary>Creates the folder and lists the source. Children become jobs. Links and special files are listed as skipped.</summary>
    private static async Task<Outcome> ExpandAsync(TransferJob job, SftpSession session, LocalSource local, CancellationToken ct)
    {
        var (source, from, target, to) = Sides(job, session, local);
        RefuseBadLocalName(job, to);
        var src = await source.FindAsync(from, ct).ConfigureAwait(false) ?? throw MacScpException.NoSuchFile(from);
        if (!src.IsDirectory) throw MacScpException.Local(src.Kind == FileKind.Symlink ? $"{from} is a link, which is not followed" : $"{from} is not a folder");

        if (await target.FindAsync(to, ct).ConfigureAwait(false) is { } existing)
        {
            if (!existing.IsDirectory) throw MacScpException.AlreadyExists(to);
        }
        else await target.MakeDirectoryAsync(to, ct).ConfigureAwait(false);

        var children = new List<ChildPlan>();
        bool upload = job.Request.Direction == TransferDirection.Upload;
        foreach (var child in (await source.ListAsync(from, ct).ConfigureAwait(false)).OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            string s = source.Join(from, child.Name), d = target.Join(to, child.Name);
            var request = new TransferRequest(job.Request.Direction, upload ? s : d, upload ? d : s, child.IsDirectory, job.Request.Move);
            children.Add(new(request, child.Kind switch
            {
                FileKind.Symlink => "link, not followed",
                FileKind.Other => "not a regular file",
                _ => upload ? null : WindowsNames.Problem(child.Name),
            }));
        }
        return new Outcome.Expanded(children);
    }

    private static void RefuseBadLocalName(TransferJob job, string to)
    {
        if (job.Request.Direction == TransferDirection.Download) WindowsNames.CheckDownload(job.Request.RemotePath, to);
    }
}
