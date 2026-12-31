using System.Diagnostics;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Transfers;

internal sealed record ChildPlan(TransferRequest Request, string? SkipReason);

internal abstract record Outcome
{
    public sealed record Done : Outcome;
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
    // The runner never deletes locally, so it gets a remover that refuses.
    private static readonly LocalSource Local = new(new NoRemover());

    private sealed class NoRemover : ILocalRemover
    {
        public void RemoveFile(string path) => throw new InvalidOperationException("A transfer must not delete " + path);
        public void RemoveTree(string path) => throw new InvalidOperationException("A transfer must not delete " + path);
    }

    public static Task<Outcome> RunAsync(TransferJob job, SftpSession session, IJobHooks hooks, CancellationToken ct) =>
        job.Request.IsDirectory ? ExpandAsync(job, session, ct) : TransferFileAsync(job, session, hooks, ct);

    private static (IFileSource Source, string From, IFileSource Target, string To) Sides(TransferJob job, SftpSession session)
    {
        var remote = new RemoteSource(session, "");
        var r = job.Request;
        return r.Direction == TransferDirection.Upload ? (Local, r.LocalPath, remote, r.RemotePath) : (remote, r.RemotePath, Local, r.LocalPath);
    }

    private static async Task<Outcome> TransferFileAsync(TransferJob job, SftpSession session, IJobHooks hooks, CancellationToken ct)
    {
        var (source, from, target, to) = Sides(job, session);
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

        // Continue a part file only if the source cannot have changed since the part was last written, else old
        // bytes would be completed with new ones. SFTP times are whole seconds, so compare at that precision: a
        // change within the same second goes unnoticed. DEFER(M2-resume-integrity)
        bool resume = await target.FindAsync(to + SftpSession.PartSuffix, ct).ConfigureAwait(false) is { Kind: FileKind.File } part
                      && src.Modified.ToUnixTimeSeconds() <= part.Modified.ToUnixTimeSeconds();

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
        await (job.Request.Direction == TransferDirection.Upload ? session.UploadAsync(from, to, resume, overwrite, Report, ct)
                                                                 : session.DownloadAsync(from, to, resume, overwrite, Report, ct)).ConfigureAwait(false);
        return new Outcome.Done();
    }

    /// <summary>Creates the folder and lists the source. Children become jobs. Links and special files are listed as skipped.</summary>
    private static async Task<Outcome> ExpandAsync(TransferJob job, SftpSession session, CancellationToken ct)
    {
        var (source, from, target, to) = Sides(job, session);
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
            var request = new TransferRequest(job.Request.Direction, upload ? s : d, upload ? d : s, child.IsDirectory);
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
