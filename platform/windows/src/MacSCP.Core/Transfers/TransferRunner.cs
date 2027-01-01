using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Transfers;

internal sealed record ChildPlan(TransferRequest Request, string? SkipReason, string? SourceFolder = null);

internal abstract record Outcome
{
    public sealed record Done(string? Remark = null, FileStamp? Arrived = null) : Outcome;
    public sealed record Skipped(string Reason) : Outcome;
    public sealed record CancelledByUser : Outcome;
    public sealed record Expanded(IReadOnlyList<ChildPlan> Children, string? Remark = null) : Outcome;
}

/// <summary>What the runner may call back into while a job runs.</summary>
internal interface IJobHooks
{
    Task<ConflictDecision> DecideAsync(ConflictInfo info, CancellationToken ct);
    void SetDestinationName(string name);
    /// <summary>Reserves a destination for this job. False when another running job is writing there.</summary>
    bool TryClaim(string destination);
    /// <summary>Keeps the real folder of the source, so that a later attempt is compared with what the first one saw.</summary>
    void SetSourceFolder(string folder);
    /// <summary>Keeps what is at the destination, for an attempt that finds nothing there any more.</summary>
    void SetReplaced(FileEntry file);
    void SetTotal(long bytes);
    /// <summary>What is known about part files, for all jobs of the queue.</summary>
    PartFiles Parts { get; }
    void Progress(long done, long total, double speed, TimeSpan? remaining);
    /// <summary>A source folder was read, and nothing was done with its list yet.</summary>
    void Listed(string folder);
}

/// <summary>Runs one job on one session. Keeps no state.</summary>
internal static class TransferRunner
{
    /// <summary>For a queue that is not meant to move files.</summary>
    internal sealed class NoRemover : ILocalRemover
    {
        public void RemoveFile(string path) => throw new InvalidOperationException("This queue must not delete " + path);
        public void RemoveTree(string path) => throw new InvalidOperationException("A transfer must not delete " + path);
    }

    public static Task<Outcome> RunAsync(TransferJob job, SftpSession session, LocalSource local, IJobHooks hooks, CancellationToken ct) =>
        job.Request.IsDirectory ? ExpandAsync(job, session, local, hooks, ct) : TransferFileAsync(job, session, local, hooks, ct);

    private static (IFileSource Source, string From, IFileSource Target, string To) Sides(TransferJob job, SftpSession session, LocalSource local)
    {
        var remote = new RemoteSource(session, "");
        var r = job.Request;
        return r.Direction == TransferDirection.Upload ? (local, r.LocalPath, remote, r.RemotePath) : (remote, r.RemotePath, local, r.LocalPath);
    }

    /// <summary>The file that may be replaced became another one while the new one was on its way.</summary>
    private sealed class TargetChangedException : Exception;

    private const int Rounds = 3;

    private static async Task<Outcome> TransferFileAsync(TransferJob job, SftpSession session, LocalSource local, IJobHooks hooks, CancellationToken ct, int round = 1, string? arrived = null)
    {
        var (source, from, target, to) = Sides(job, session, local);
        if (job.DestinationName is { } renamed) to = target.Join(target.Parent(to), renamed);
        RefuseBadLocalName(job, to);

        var around = job.SourceFolder;
        if (around is null && NeedsRealFolder(job)) hooks.SetSourceFolder(around = await source.RealFolderAsync(source.Parent(from), ct).ConfigureAwait(false));
        var src = await FindSourceFileAsync(source, from, around, ct).ConfigureAwait(false);

        var into = job.Request.TargetFolder;
        if (!await IsStillInAsync(target, to, into).ConfigureAwait(false)) throw Replaced(to);
        bool overwrite = false;
        var like = job.Replaced ?? job.Request.Like;
        FileStamp? agreed = null;
        var agreedKind = FileKind.File;
        if (await target.FindAsync(to, ct).ConfigureAwait(false) is { } existing)
        {
            if (existing.IsDirectory) throw MacScpException.AlreadyExists(to);
            hooks.SetReplaced(like = existing);
            (agreed, agreedKind) = (FileStamp.Of(existing), existing.Kind);
            var decision = await hooks.DecideAsync(new(target.LastComponent(to), job.Request.Direction, src.Size, src.Modified, existing.Size, existing.Modified, existing.Kind == FileKind.Symlink), ct).ConfigureAwait(false);
            // It arrived completely before the question, and nobody will continue it now.
            if (arrived is not null && decision.Action != ConflictAction.Overwrite)
                try
                {
                    // Our own file, so not into the Recycle Bin.
                    if (job.Request.Direction == TransferDirection.Download) File.Delete(arrived);
                    else await target.RemoveFileAsync(arrived, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e) when (e is MacScpException or IOException or UnauthorizedAccessException) { }
            ct.ThrowIfCancellationRequested();
            switch (decision.Action)
            {
                case ConflictAction.Skip: return new Outcome.Skipped("already exists");
                case ConflictAction.Cancel: return new Outcome.CancelledByUser();
                case ConflictAction.Overwrite: overwrite = true; break;
                case ConflictAction.KeepBoth:
                    var name = await FreeNameAsync(target, to, hooks, ct).ConfigureAwait(false);
                    to = target.Join(target.Parent(to), name);
                    RefuseBadLocalName(job, to);
                    hooks.SetDestinationName(name);
                    break;
            }
            // The question may have been open for hours.
            if (!await IsStillInAsync(target, to, into).ConfigureAwait(false)) throw Replaced(to);
            src = await FindSourceFileAsync(source, from, around, ct).ConfigureAwait(false);
        }

        // The name of the part file says which source it came from: server, path, size and time. So another file, or a
        // changed one, never continues it. And where it goes, because long names are cut and two copies of one file would share it.
        // Size and time have a half of their own (see PartFiles). The PC counts, because two can send the same path to one account.
        // SFTP times are whole seconds: a change on the server within the same second that keeps the size goes unnoticed. DEFER(M2-resume-integrity)
        var server = session.Settings;
        var pair = string.Join('\0', Environment.MachineName, server.Username, server.Host, server.Port, job.Request.Direction, from, to);
        var id = Hash(pair, PartFiles.PairLength) + Hash(string.Join('\0', pair, src.Size, src.Modified.UtcTicks), PartFiles.VersionLength);
        var part = SftpSession.PartPath(to, id);
        var older = await hooks.Parts.OlderAsync(target, part, ct).ConfigureAwait(false);
        FileEntry? written = null;
        bool resume = await target.FindAsync(part, ct).ConfigureAwait(false) is { Kind: FileKind.File };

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
        string? remark = null;
        // Beside the old file it is a new one of ours: not open to more people than that one, nor than a new file is.
        // Its group can be another one, which gets no more than everyone had.
        if (like is not null && to != job.Request.RemotePath)
        {
            var mode = like.Permissions & 0x1A4;
            like = like with { Owner = null, Permissions = mode & (~0x38 | (mode & 7) << 3) };
        }
        async Task EnsureSameAsync()
        {
            var now = await target.FindAsync(to, ct).ConfigureAwait(false);
            if (now is not null && now.Kind != agreedKind || now is not null && FileStamp.Of(now) != agreed) throw new TargetChangedException();
        }
        try
        {
            if (job.Request.Direction == TransferDirection.Upload) remark = await session.UploadAsync(from, to, resume, overwrite, id, Report, around, into, like, EnsureSameAsync, older.Count == 0 ? null : e => written = e, ct).ConfigureAwait(false);
            else await session.DownloadAsync(from, to, resume, overwrite, id, Report, EnsureSameAsync, ct).ConfigureAwait(false);
        }
        catch (TargetChangedException)
        {
            // Asked again, about the file that is there now. What arrived is kept for the answer.
            if (round == Rounds) throw MacScpException.Local($"{to} changes all the time, so it was not replaced");
            return await TransferFileAsync(job with { SourceFolder = around }, session, local, hooks, ct, round + 1, part).ConfigureAwait(false);
        }
        hooks.Parts.Forget(target, part);
        foreach (var old in older) if (await RemoveOlderAsync(old).ConfigureAwait(false)) hooks.Parts.Forget(target, old);
        FileStamp? stamp = null;
        if (job.Request is { Direction: TransferDirection.Upload, Replaces: not null })
            try { stamp = await target.FindAsync(to, ct).ConfigureAwait(false) is { Kind: FileKind.File } now && now.Size == src.Size ? FileStamp.Of(now) : null; }
            catch (Exception e) when (e is MacScpException or OperationCanceledException) { }   // The file has arrived. That counts.
        var kept = job.Request.Move ? await RemoveOriginalAsync(source, from, src, around).ConfigureAwait(false) : null;
        string?[] remarks = [remark, kept, await TellFromBeforeAsync().ConfigureAwait(false)];
        return new Outcome.Done(remarks.Any(r => r is not null) ? string.Join("; ", remarks.Where(r => r is not null)) : null, stamp);

        // Nobody can prove whose these are, so they are named and never removed.
        async Task<string?> TellFromBeforeAsync()
        {
            var names = new List<string>();
            foreach (var old in hooks.Parts.TakeFromBefore(target, to))
                try { if (await target.FindAsync(old, ct).ConfigureAwait(false) is { Kind: FileKind.File }) names.Add(target.LastComponent(old)); }
                catch (Exception e) when (e is MacScpException or OperationCanceledException) { }   // The file has arrived. That counts.
            if (names.Count == 0) return null;
            var list = string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" and {names.Count - 3} more" : "");
            return $"beside it is what looks like an unfinished transfer of an older MacSCP, which was left there: {list}";
        }

        // The file has arrived. That counts, so whatever goes wrong here leaves the old part file where it is.
        async Task<bool> RemoveOlderAsync(string old)
        {
            try
            {
                if (!await IsStillInAsync(target, old, into).ConfigureAwait(false)) return false;
                return job.Request.Direction == TransferDirection.Download ? NativeFile.RemovePart(old) : written is not null && await session.RemoveOldPartAsync(old, written, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is MacScpException or OperationCanceledException) { return false; }
        }
    }

    private static Task<string> FreeNameAsync(IFileSource target, string to, IJobHooks hooks, CancellationToken ct)
    {
        var folder = target.Parent(to);
        return ConflictNaming.UniqueNameAsync(target.LastComponent(to),
            async n => await target.FindAsync(target.Join(folder, n), ct).ConfigureAwait(false) is not null || !hooks.TryClaim(target.Join(folder, n)));
    }

    private static string Hash(string text, int length) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..length];

    // A plain download has no need to know: a server can send what it likes under any name.
    private static bool NeedsRealFolder(TransferJob job) => job.Request.Move || job.Request.Direction == TransferDirection.Upload;

    private static async Task<FileEntry> FindSourceFileAsync(IFileSource source, string path, string? folder, CancellationToken ct)
    {
        if (!await IsStillInAsync(source, path, folder).ConfigureAwait(false)) throw Replaced(path);
        var src = await source.FindAsync(path, ct).ConfigureAwait(false) ?? throw MacScpException.NoSuchFile(path);
        if (src.Kind == FileKind.File) return src;
        throw MacScpException.Local(src.Kind == FileKind.Symlink ? $"{path} is a link, which is not followed" : $"{path} is not a regular file");
    }

    // Not cancellable: the copy is complete, so the job is done whatever happens to the original.
    private static async Task<string?> RemoveOriginalAsync(IFileSource source, string path, FileEntry copied, string? folder)
    {
        try
        {
            if (!await IsStillInAsync(source, path, folder).ConfigureAwait(false)) return "copied, original kept because its folder was replaced meanwhile";
            var now = await source.FindAsync(path).ConfigureAwait(false);
            if (now is null || now.Kind != FileKind.File || now.Size != copied.Size || now.Modified != copied.Modified) return "copied, original kept because it changed meanwhile";
            await source.RemoveFileAsync(path).ConfigureAwait(false);
            return null;
        }
        catch (MacScpException e) { return "copied, but the original is still there: " + e.Message; }
    }

    private static MacScpException Replaced(string path) => MacScpException.Local($"{path} is no longer where it was, because a folder on the way was replaced");

    // Someone who can write to the source could swap a folder for a link while the move runs, and so steer the
    // read or the delete somewhere else. SFTP v3 and Windows paths leave a short moment between this check and the delete.
    private static async Task<bool> IsStillInAsync(IFileSource source, string path, string? folder) =>
        folder is null || await source.RealFolderAsync(source.Parent(path)).ConfigureAwait(false) == folder;

    /// <summary>After a move: removes the source folders, deepest first. One that still has something in it stays.</summary>
    public static async Task<List<TransferJob>> RemoveEmptiedAsync(IReadOnlyList<TransferJob> folders, SftpSession session, LocalSource local)
    {
        var gone = new List<TransferJob>();
        foreach (var job in folders.OrderByDescending(f => f.Request.LocalPath.Length))
        {
            var (source, from, _, _) = Sides(job, session, local);
            try { if (!await IsStillInAsync(source, from, job.SourceFolder).ConfigureAwait(false)) continue; await source.RemoveEmptyFolderAsync(from).ConfigureAwait(false); gone.Add(job); }
            catch (MacScpException e) { if (e.Kind == ErrorKind.NoSuchFile) gone.Add(job); }
        }
        return gone;
    }

    /// <summary>Creates the folder and lists the source. Children become jobs. Links and special files are listed as skipped.</summary>
    private static async Task<Outcome> ExpandAsync(TransferJob job, SftpSession session, LocalSource local, IJobHooks hooks, CancellationToken ct)
    {
        var (source, from, target, to) = Sides(job, session, local);
        if (job.DestinationName is { } renamed) to = target.Join(target.Parent(to), renamed);
        RefuseBadLocalName(job, to);
        var src = await source.FindAsync(from, ct).ConfigureAwait(false) ?? throw MacScpException.NoSuchFile(from);
        if (!src.IsDirectory) throw MacScpException.Local(src.Kind == FileKind.Symlink ? $"{from} is a link, which is not followed" : $"{from} is not a folder");

        string? real = null;
        if (NeedsRealFolder(job) || job.SourceFolder is not null)   // A download of a picked link knows it too, and promises to read only that.
        {
            real = await source.RealFolderAsync(from, ct).ConfigureAwait(false);
            if (job.SourceFolder is { } around && real != source.Join(around, source.LastComponent(from))) throw Replaced(from);
            // The path was a folder before it was resolved. If it still is one, no link was resolved.
            if (await source.FindAsync(from, ct).ConfigureAwait(false) is not { IsDirectory: true }) throw Replaced(from);
        }

        var into = job.Request.TargetFolder;
        for (int round = 1; ; round++)
        {
            if (!await IsStillInAsync(target, to, into).ConfigureAwait(false)) throw Replaced(to);
            var existing = await target.FindAsync(to, ct).ConfigureAwait(false);
            if (existing is { IsDirectory: true }) break;
            if (existing is null) { await target.MakeDirectoryAsync(to, ct).ConfigureAwait(false); break; }
            if (existing.Kind != FileKind.Symlink) throw MacScpException.AlreadyExists(to);
            // Writing through it would put the files where whoever made the link wanted them.
            if (round > Rounds) throw MacScpException.Local($"{to} changes all the time, so it was not replaced");
            var decision = await hooks.DecideAsync(new(target.LastComponent(to), job.Request.Direction, 0, src.Modified, existing.Size, existing.Modified, DestinationIsLink: true, SourceIsFolder: true), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            switch (decision.Action)
            {
                case ConflictAction.Skip: return new Outcome.Skipped("already exists");
                case ConflictAction.Cancel: return new Outcome.CancelledByUser();
                case ConflictAction.KeepBoth:
                    var name = await FreeNameAsync(target, to, hooks, ct).ConfigureAwait(false);
                    to = target.Join(target.Parent(to), name);
                    RefuseBadLocalName(job, to);
                    hooks.SetDestinationName(name);
                    break;
                case ConflictAction.Overwrite:
                    // The question may have been open for hours. Only the link that it was about goes, and never what it leads to.
                    if (await IsStillInAsync(target, to, into).ConfigureAwait(false) && await target.FindAsync(to, ct).ConfigureAwait(false) == existing) await target.RemoveFileAsync(to, ct).ConfigureAwait(false);
                    break;
            }
        }
        string? inside = null;
        if (into is not null)
        {
            // The folder may be there under a name in another case, so its real name is asked for. It is one below "into", and no link leads there.
            inside = await target.RealFolderAsync(to, ct).ConfigureAwait(false);
            if (Trim(target.Parent(inside)) != Trim(into) || await target.FindAsync(to, ct).ConfigureAwait(false) is not { IsDirectory: true }) throw Replaced(to);
        }

        var children = new List<ChildPlan>();
        bool upload = job.Request.Direction == TransferDirection.Upload;
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var (found, hidden) = await source.ListCountingAsync(from, ct).ConfigureAwait(false);
        hooks.Listed(from);
        if (real is not null && await source.RealFolderAsync(from, ct).ConfigureAwait(false) != real) throw Replaced(from);
        foreach (var child in found.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            string s = source.Join(from, child.Name), d = target.Join(to, child.Name);
            var request = new TransferRequest(job.Request.Direction, upload ? s : d, upload ? d : s, child.IsDirectory, job.Request.Move, TargetFolder: inside);
            children.Add(new(request, child.Kind switch
            {
                FileKind.Symlink => "link, not followed",
                FileKind.Other => "not a regular file",
                // "A" and "a" are two files on the server and one here. The second would replace the first.
                _ => upload ? null : WindowsNames.Problem(child.Name) ?? (taken.Add(child.Name) ? null : "differs from another name only in upper and lower case"),
            }, real));
        }
        return new Outcome.Expanded(children, hidden == 0 ? null : $"{hidden:N0} left out, because the {(hidden == 1 ? "name contains" : "names contain")} a line break or another character that cannot be used");
    }

    // Windows ends the root of a drive or share with a backslash in one place and without in another. On a server it is a letter like any other.
    private static string Trim(string folder) => folder.StartsWith('/') ? folder : folder.TrimEnd('\\');

    private static void RefuseBadLocalName(TransferJob job, string to)
    {
        if (job.Request.Direction == TransferDirection.Download) WindowsNames.CheckDownload(job.Request.RemotePath, to);
    }
}
