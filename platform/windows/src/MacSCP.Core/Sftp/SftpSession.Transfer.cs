using MacSCP.Core.Files;
using Microsoft.Win32.SafeHandles;
using Tmds.Ssh;

namespace MacSCP.Core.Sftp;

public sealed partial class SftpSession
{
    // 16 requests of 32 KB in flight. Measured against the test container: 133 MB/s up, against 11 with one.
    internal const int ChunkSize = 32 * 1024, Window = 16;
    private const UnixFilePermissions DefaultMode = UnixFilePermissions.UserRead | UnixFilePermissions.UserWrite | UnixFilePermissions.GroupRead | UnixFilePermissions.OtherRead;
    private const int OthersMask = 0x3F;   // octal 077
    private const UnixFilePermissions PrivateMode = UnixFilePermissions.UserRead | UnixFilePermissions.UserWrite;

    /// <summary>
    /// Downloads to <c>local.macscp-part</c> and renames it into place only when every byte has arrived, so an
    /// interrupted download never looks finished. With <paramref name="resume"/> an existing part file is
    /// continued. A cancelled or failed transfer keeps the part file.
    /// </summary>
    /// <param name="partId">Goes into the name of the part file. Transfers with another id never continue it.</param>
    /// <param name="overwrite">Without it a file that is there, or appears meanwhile, is left alone and the transfer fails. A link to a folder counts as a file: only the link goes.</param>
    /// <param name="ensureSame">Called when everything has arrived, just before an old file goes. Throws when that is not the one that may go. The part file stays.</param>
    public async Task DownloadAsync(string remote, string local, bool resume = false, bool overwrite = false, string? partId = null, Action<long, long>? progress = null, Func<Task>? ensureSame = null, CancellationToken ct = default)
    {
        WindowsNames.CheckDownload(remote, local);
        var info = await StatAsync(remote, ct).ConfigureAwait(false);
        if (info.Kind != FileKind.File) throw MacScpException.Local($"{remote} is not a regular file");
        bool folderLink = overwrite && IsLinkToFolder(local);
        if (!folderLink && Directory.Exists(local) || !overwrite && File.Exists(local)) throw MacScpException.AlreadyExists(local);
        long total = info.Size;
        var part = PartPath(local, partId);
        var replaced = File.Exists(local) ? File.GetAttributes(local) : 0;
        if (replaced != 0) CheckReplaceable(local, replaced);   // Now, not after gigabytes have arrived.

        using var source = await RunAsync(remote, async (c, t) => await c.OpenFileAsync(remote, FileAccess.Read, null, t.Token).ConfigureAwait(false), ct).ConfigureAwait(false)
            ?? throw MacScpException.NoSuchFile(remote);
        try
        {
            using (var file = OpenLocalPart(part, resume, total, out long done))
            {
                NativeFile.MarkAsForeign(part);   // Before the data, so that the file never has its real name without the mark. The time is set after it.
                progress?.Invoke(done, total);
                await PipelineAsync(remote, done, total,
                    async (offset, buffer, t) =>
                    {
                        int got = 0;
                        while (got < buffer.Length)   // A server may answer with less than was asked for.
                        {
                            int n = await source.ReadAtAsync(buffer[got..], offset + got, t).ConfigureAwait(false);
                            if (n == 0) throw MacScpException.Local($"{remote} ended early: got {offset + got} of {total} bytes");
                            got += n;
                        }
                    },
                    async (offset, buffer) => { await RandomAccess.WriteAsync(file, buffer, offset, ct).ConfigureAwait(false); progress?.Invoke(offset + buffer.Length, total); },
                    ct).ConfigureAwait(false);
                File.SetLastWriteTimeUtc(file, info.Modified.UtcDateTime);
            }
            if (overwrite && ensureSame is not null) await ensureSame().ConfigureAwait(false);
            // Windows moves nothing over a folder, and a link to one is a folder to it. Not recursive, so what it leads to stays,
            // and a real folder that took its place meanwhile goes only when it is empty.
            if (folderLink && IsLinkToFolder(local)) Directory.Delete(local, recursive: false);
            try { File.Move(part, local, overwrite); }
            catch (IOException) when (!overwrite && File.Exists(local)) { throw MacScpException.AlreadyExists(local); }
            if ((replaced & FileAttributes.Hidden) != 0)
                try { File.SetAttributes(local, File.GetAttributes(local) | FileAttributes.Hidden); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // The file has arrived. That counts.
        }
        catch (Exception e) when (e is not SftpException && e is IOException or UnauthorizedAccessException)
        {
            throw MacScpException.Local($"Cannot write {local}: {e.Message}", e);
        }
    }

    /// <summary>
    /// Uploads through <c>remote.macscp-part</c>, same rules as <see cref="DownloadAsync"/>. An existing file is
    /// replaced only after the whole file arrived. SFTP v3 cannot rename over a file, so it is removed first and
    /// there is a short moment without it. Cancelling does not interrupt that moment.
    /// </summary>
    /// <param name="like">Gives the rights and the owner when the file it replaces has gone meanwhile.</param>
    /// <param name="written">Told what the server says about the part file when all bytes are in it. The time is that of the clock of the server.</param>
    /// <returns>What the server did not accept although the file arrived, or null.</returns>
    public async Task<string?> UploadAsync(string local, string remote, bool resume = false, bool overwrite = false, string? partId = null, Action<long, long>? progress = null, string? folder = null, string? targetFolder = null, FileEntry? like = null, Func<Task>? ensureSame = null, Action<FileEntry>? written = null, CancellationToken ct = default)
    {
        SafeFileHandle input;
        try { input = File.OpenHandle(local, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.SequentialScan); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { throw MacScpException.NoSuchFile(local); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw MacScpException.Local($"Cannot read {local}: {e.Message}", e); }
        using var _ = input;
        // Checked on the open file, so nothing can be swapped between this check and the reading.
        try { if (folder is not null && !NativeFile.IsIn(input, local, folder)) throw MacScpException.Local($"{local} is no longer where it was, because a folder on the way was replaced"); }
        catch (IOException e) { throw MacScpException.Local($"Cannot read {local}: {e.Message}", e); }
        long total = RandomAccess.GetLength(input);
        var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(input));
        var part = PartPath(remote, partId);

        // Windows has no mode bits: keep the mode of the file being replaced, otherwise the usual 0644.
        var mode = like is null ? DefaultMode : like.Kind == FileKind.File ? (UnixFilePermissions)(like.Permissions & 0x1FF) : PrivateMode;
        var owner = like is { Kind: FileKind.File } ? like.Owner : null;
        if (await FindAsync(remote, ct).ConfigureAwait(false) is { } existing)
        {
            if (existing.IsDirectory || !overwrite) throw MacScpException.AlreadyExists(remote);
            // For a link, the file it points at has the mode that counts. When that cannot be told, stay private.
            var replaced = existing.Kind == FileKind.Symlink ? await AttributesAsync(remote, true, ct).ConfigureAwait(false) : existing;
            mode = replaced is { Kind: FileKind.File } ? (UnixFilePermissions)(replaced.Permissions & 0x1FF) : PrivateMode;
            owner = replaced?.Owner;
        }

        long offset = 0, partSize = 0;
        var old = await FindAsync(part, ct).ConfigureAwait(false);
        // Our own part files are private. One that others may read or write is not ours, or was tampered with.
        if (resume && old is { Kind: FileKind.File } && (old.Permissions & OthersMask) == 0 && old.Size <= total)
        {
            // A server may apply the requests of one window in any order, so the last window can have holes.
            partSize = old.Size;
            offset = Math.Max(0, old.Size - (long)Window * ChunkSize);
        }
        if (offset == 0 && old is not null) await RemoveFileAsync(part, ct).ConfigureAwait(false);   // Removes a planted link itself.

        using var output = await RunAsync(part, async (c, t) => offset == 0
            ? await c.CreateNewFileAsync(part, FileAccess.Write, new FileOpenOptions { CreatePermissions = PrivateMode }, t.Token).ConfigureAwait(false)
            : await c.OpenFileAsync(part, FileAccess.Write, null, t.Token).ConfigureAwait(false), ct).ConfigureAwait(false)
            ?? throw MacScpException.NoSuchFile(part);
        if (offset > 0)
        {
            // SFTP v3 cannot refuse links when opening, so check what was opened. DEFER(M1-part-race)
            var opened = await RunAsync(part, (_, t) => output.GetAttributesAsync(t.Token).AsTask(), ct).ConfigureAwait(false);
            if (opened.FileType != UnixFileType.RegularFile || opened.Length != partSize || ((int)opened.Permissions & OthersMask) != 0)
                throw MacScpException.Local($"{part} changed while resuming. Stopped.");
        }

        // SFTP v3 cannot open a file inside a folder it holds, so the path is looked at again before each step that gives something away.
        async Task EnsureFolderAsync()
        {
            if (targetFolder is not null && await RealPathAsync(PosixPath.Parent(remote), ct).ConfigureAwait(false) != targetFolder)
                throw MacScpException.Local($"{remote} is no longer where it was, because a folder on the way was replaced");
        }
        await EnsureFolderAsync().ConfigureAwait(false);
        progress?.Invoke(offset, total);
        await PipelineAsync(part, offset, total,
            async (at, buffer, t) =>
            {
                int got = 0;
                while (got < buffer.Length)
                {
                    int n;
                    try { n = await RandomAccess.ReadAsync(input, buffer[got..], at + got, t).ConfigureAwait(false); }
                    catch (IOException e) { throw MacScpException.Local($"Cannot read {local}: {e.Message}", e); }
                    if (n == 0) throw MacScpException.Local($"{local} became shorter during the upload");
                    got += n;
                }
                await output.WriteAtAsync(buffer, at, t).ConfigureAwait(false);
            },
            (at, buffer) => { progress?.Invoke(at + buffer.Length, total); return ValueTask.CompletedTask; }, ct).ConfigureAwait(false);

        if (written is not null)
        {
            var a = await RunAsync(part, (_, t) => output.GetAttributesAsync(t.Token).AsTask(), ct).ConfigureAwait(false);
            written(Entry(PosixPath.LastComponent(part), a.FileType, a.Length, a.LastWriteTime, a.Permissions) with { Owner = (a.Uid, a.Gid) });
        }
        // On the open handle, not by path. The file is private until this point, and stays so in a folder that is not the one that was meant.
        await EnsureFolderAsync().ConfigureAwait(false);
        if (overwrite && ensureSame is not null) await ensureSame().ConfigureAwait(false);   // Now too, because a part file that others may read is not continued.
        // Some servers refuse this, and SFTP v3 has no dates before 1970 or after 2106. Neither is worth losing the upload.
        var refused = new List<string>();
        // The new file is ours, and the old one may not have been. Before the rights, because a new owner takes some of them away.
        if (owner is { } was)
        {
            var ours = await RunAsync(part, (_, t) => output.GetAttributesAsync(t.Token).AsTask(), ct).ConfigureAwait(false);
            if ((ours.Uid, ours.Gid) != was && !await TrySetAsync((_, t) => output.SetAttributesAsync(ids: was, cancellationToken: t)).ConfigureAwait(false))
            {
                if (ours.Uid != was.Uid) refused.Add("owner");
                // Only root gives files away, but everyone may choose among their own groups.
                if (ours.Gid != was.Gid && (ours.Uid == was.Uid || !await TrySetAsync((_, t) => output.SetAttributesAsync(ids: (ours.Uid, was.Gid), cancellationToken: t)).ConfigureAwait(false)))
                {
                    refused.Add("group");
                    // What the old group was allowed is not for ours. It gets what everyone gets.
                    var others = (UnixFilePermissions)(((int)mode & 7) << 3) & mode;
                    var less = (UnixFilePermissions)((int)mode & ~0x38) | others;
                    if (less != mode) refused.Add("rights");
                    mode = less;
                }
            }
        }
        if (!await TrySetAsync((_, t) => output.SetAttributesAsync(permissions: mode, cancellationToken: t)).ConfigureAwait(false) && !refused.Contains("rights")) refused.Add("rights");
        if (modified.ToUnixTimeSeconds() is < 0 or > uint.MaxValue || !await TrySetAsync((_, t) => output.SetAttributesAsync(times: (modified, modified), cancellationToken: t)).ConfigureAwait(false)) refused.Add("date");
        async Task<bool> TrySetAsync(Func<SftpClient, CancellationToken, ValueTask> set)
        {
            try { await RunAsync(part, set, ct).ConfigureAwait(false); return true; }
            catch (MacScpException e) when (e.Kind is ErrorKind.PermissionDenied or ErrorKind.Sftp) { return false; }
        }
        await RunAsync(part, (_, t) => output.CloseAsync(t), ct).ConfigureAwait(false);
        await EnsureFolderAsync().ConfigureAwait(false);   // Or the old file that is deleted now could be another one.
        if (await FindAsync(remote, ct).ConfigureAwait(false) is not null)
        {
            if (!overwrite) throw MacScpException.AlreadyExists(remote);
            if (ensureSame is not null) await ensureSame().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // From here on it goes to the end, or a cancel would leave neither the old file nor the new one under this name.
            ct = CancellationToken.None;
            await RemoveFileAsync(remote, ct).ConfigureAwait(false);
        }
        await RenameAsync(part, remote, ct).ConfigureAwait(false);
        return refused.Count == 0 ? null : $"the server did not take over its {string.Join(refused.Count > 2 ? ", " : " and ", refused)}";
    }

    /// <summary>
    /// Removes a part file that nothing can continue, unless somebody may still be writing to it. SFTP cannot tell that,
    /// so a file with a recent change stays: an upload that gets no answer for <see cref="ConnectionSettings.OperationTimeout"/>
    /// gives up, and one that gets answers changes the file. One that is not private is not ours, or is just getting its real name.
    /// </summary>
    /// <param name="written">A file of ours that was written just now.</param>
    internal async Task<bool> RemoveOldPartAsync(string part, FileEntry written, CancellationToken ct)
    {
        if (await FindAsync(part, ct).ConfigureAwait(false) is not { Kind: FileKind.File, Owner: { } owner } old || (old.Permissions & OthersMask) != 0
            || owner.Uid != written.Owner?.Uid || written.Modified - old.Modified < 4 * Settings.OperationTimeout) return false;
        await RemoveFileAsync(part, ct).ConfigureAwait(false);
        return true;
    }

    private static bool IsLinkToFolder(string local)
    {
        try
        {
            var item = new DirectoryInfo(local);
            return item.Exists && item.Attributes.HasFlag(FileAttributes.ReparsePoint) && item.LinkTarget is { } target && !IsDrive(target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>A drive that is mounted in a folder can look like a link, and removing that would take the drive away from there.</summary>
    internal static bool IsDrive(string linkTarget) => linkTarget.Contains("Volume{", StringComparison.OrdinalIgnoreCase);

    private static void CheckReplaceable(string local, FileAttributes attributes)
    {
        if (attributes.HasFlag(FileAttributes.ReadOnly)) throw MacScpException.Local($"{local} is read only");
        if (NativeFile.WhyNotReplaceable(local) is { } reason) throw MacScpException.Local($"Cannot replace {local}: {reason}");
    }

    // Keeps up to Window chunks in flight and hands them on strictly in order, so what was reported or written
    // is always one unbroken run from the start.
    private async Task PipelineAsync(string path, long from, long total, Func<long, Memory<byte>, CancellationToken, Task> transfer,
                                     Func<long, Memory<byte>, ValueTask> completed, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var inFlight = new Queue<(Task Task, long Offset, Memory<byte> Buffer)>();
        var free = new Stack<byte[]>();
        try
        {
            long next = from;
            while (next < total || inFlight.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (next < total && inFlight.Count < Window)
                {
                    var array = free.TryPop(out var used) ? used : new byte[ChunkSize];
                    var buffer = array.AsMemory(0, (int)Math.Min(ChunkSize, total - next));
                    inFlight.Enqueue((transfer(next, buffer, stop.Token), next, buffer));
                    next += buffer.Length;
                    continue;
                }
                var (task, offset, data) = inFlight.Peek();
                await task.WaitAsync(Settings.OperationTimeout, ct).ConfigureAwait(false);
                inFlight.Dequeue();
                await completed(offset, data).ConfigureAwait(false);
                System.Runtime.InteropServices.MemoryMarshal.TryGetArray<byte>(data, out var segment);
                free.Push(segment.Array!);
            }
        }
        catch (TimeoutException) { throw TimedOut(); }
        catch (Exception e) when (Map(e, path) is { } mapped) { throw mapped; }
        finally
        {
            // Nothing may touch the files or the buffers once this method has returned.
            stop.Cancel();
            foreach (var (task, _, _) in inFlight)
                await task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// A resume continues only a plain file with one link. Everything else starts afresh: whatever is at the path
    /// is removed (a planted link itself, never its target) and the file is created exclusively.
    /// </summary>
    private static SafeFileHandle OpenLocalPart(string part, bool resume, long total, out long offset)
    {
        offset = 0;
        if (resume && NativeFile.OpenPart(part) is { } existing)
        {
            offset = RandomAccess.GetLength(existing);
            if (offset <= total) return existing;
            existing.Dispose();
            offset = 0;
        }
        var attributes = new FileInfo(part).Attributes;
        if ((int)attributes != -1)
        {
            // A folder junction is removed as a link. A real folder with content makes this fail, as it should.
            if (attributes.HasFlag(FileAttributes.Directory)) Directory.Delete(part, recursive: false); else File.Delete(part);
        }
        return File.OpenHandle(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.Asynchronous);
    }
}
