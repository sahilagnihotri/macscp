using MacSCP.Core.Files;
using Tmds.Ssh;

namespace MacSCP.Core.Sftp;

public sealed partial class SftpSession
{
    public Task<string> RealPathAsync(string path, CancellationToken ct = default) =>
        RunAsync(path, (c, t) => c.GetRealPathAsync(path, t.Token).AsTask(), ct);

    public Task<string> ReadLinkAsync(string path, CancellationToken ct = default) =>
        RunAsync(path, (c, t) => c.GetLinkTargetAsync(path, t.Token).AsTask(), ct);

    /// <summary>Follows links.</summary>
    public async Task<FileEntry> StatAsync(string path, CancellationToken ct = default) =>
        await AttributesAsync(path, true, ct).ConfigureAwait(false) ?? throw MacScpException.NoSuchFile(path);

    /// <summary>Does not follow links.</summary>
    public async Task<FileEntry> LstatAsync(string path, CancellationToken ct = default) =>
        await FindAsync(path, ct).ConfigureAwait(false) ?? throw MacScpException.NoSuchFile(path);

    /// <summary>Like <see cref="LstatAsync"/>, but null when nothing is there. A dangling link is something.</summary>
    public Task<FileEntry?> FindAsync(string path, CancellationToken ct = default) => AttributesAsync(path, false, ct);

    private Task<FileEntry?> AttributesAsync(string path, bool follow, CancellationToken ct) => RunAsync(path, async (c, t) =>
    {
        var a = await c.GetAttributesAsync(path, follow, [], t.Token).ConfigureAwait(false);
        return a is null ? null : Entry(PosixPath.LastComponent(path), a.FileType, a.Length, a.LastWriteTime, a.Permissions) with { Owner = (a.Uid, a.Gid) };
    }, ct);

    private static FileEntry Entry(string name, UnixFileType type, long length, DateTimeOffset modified, UnixFilePermissions permissions) =>
        new(name, type switch
        {
            UnixFileType.RegularFile => FileKind.File,
            UnixFileType.Directory => FileKind.Directory,
            UnixFileType.SymbolicLink => FileKind.Symlink,
            _ => FileKind.Other,
        }, length, modified, (int)permissions & 0xFFF);

    /// <summary>Entries without "." and "..", links not followed, in the order the server returns them.</summary>
    public Task<IReadOnlyList<FileEntry>> ListAsync(string path, CancellationToken ct = default) =>
        RunAsync<IReadOnlyList<FileEntry>>(path, async (c, t) =>
        {
            var result = new List<FileEntry>();
            var options = new Tmds.Ssh.EnumerationOptions { FollowFileLinks = false, FollowDirectoryLinks = false, FileTypeFilter = AllTypes };
            var entries = c.GetDirectoryEntriesAsync(path,
                (ref SftpFileEntry e) => Entry(e.FileName.ToString(), e.FileType, e.Length, e.LastWriteTime, e.Permissions), options);
            await foreach (var entry in entries.WithCancellation(t.Token).ConfigureAwait(false))
            {
                // A name must be one path component. A hostile server could otherwise send "../../x" and steer a
                // later operation, such as a recursive delete, outside the listed folder.
                if (entry.Name is "" or "." or ".." || entry.Name.AsSpan().IndexOfAny('/', '\0') >= 0)
                    throw MacScpException.Local($"The server returned an unsafe file name in {path}");
                result.Add(entry);
                if (result.Count % 1000 == 0) t.CancelAfter(Settings.OperationTimeout);   // The limit is per answer, not per folder.
            }
            return result;
        }, ct);

    private const UnixFileTypeFilter AllTypes = UnixFileTypeFilter.RegularFile | UnixFileTypeFilter.Directory | UnixFileTypeFilter.SymbolicLink
        | UnixFileTypeFilter.CharacterDevice | UnixFileTypeFilter.BlockDevice | UnixFileTypeFilter.Socket | UnixFileTypeFilter.Fifo;

    public Task MakeDirectoryAsync(string path, CancellationToken ct = default) =>
        PreciselyAsync(path, () => RunAsync(path, (c, t) => c.CreateNewDirectoryAsync(path, false, (UnixFilePermissions)Convert.ToInt32("755", 8), t), ct), ct);

    /// <summary>Creates an empty file. Fails with AlreadyExists when something is there.</summary>
    public Task TouchAsync(string path, CancellationToken ct = default) =>
        PreciselyAsync(path, () => RunAsync(path, async (c, t) =>
        {
            using var file = await c.CreateNewFileAsync(path, FileAccess.Write, new FileOpenOptions { CreatePermissions = DefaultMode }, t).ConfigureAwait(false);
            await file.CloseAsync(t).ConfigureAwait(false);
        }, ct), ct);

    public Task CreateSymlinkAsync(string target, string path, CancellationToken ct = default) =>
        !CanSend(target) ? throw NotUtf8(target) : PreciselyAsync(path, () => RunAsync(path, (c, t) => c.CreateSymbolicLinkAsync(path, target, t), ct), ct);

    /// <summary>Never overwrites: SFTP refuses when the new name is taken.</summary>
    public Task RenameAsync(string from, string to, CancellationToken ct = default) =>
        !CanSend(to) ? throw NotUtf8(to) : PreciselyAsync(to, () => RunAsync(from, (c, t) => c.RenameAsync(from, to, t), ct), ct);

    // OpenSSH answers a bare "failure" when the name is taken. Give callers the precise reason.
    private async Task PreciselyAsync(string created, Func<Task> operation, CancellationToken ct)
    {
        try { await operation().ConfigureAwait(false); }
        catch (MacScpException e) when (IsFailure(e))
        {
            if (await FindAsync(created, ct).ConfigureAwait(false) is not null) throw MacScpException.AlreadyExists(created);
            throw;
        }
    }

    public Task ChmodAsync(string path, int mode, CancellationToken ct = default) =>
        RunAsync(path, (c, t) => c.SetAttributesAsync(path, permissions: (UnixFilePermissions)(mode & 0xFFF), cancellationToken: t), ct);

    /// <summary>Removes a file or a link, never what a link points at.</summary>
    public async Task RemoveFileAsync(string path, CancellationToken ct = default)
    {
        await LstatAsync(path, ct).ConfigureAwait(false);   // The library reports success for a file that is not there.
        await RunAsync(path, (c, t) => c.DeleteFileAsync(path, t), ct).ConfigureAwait(false);
    }

    public async Task RemoveDirectoryAsync(string path, CancellationToken ct = default)
    {
        await LstatAsync(path, ct).ConfigureAwait(false);
        await RunAsync(path, (c, t) => c.DeleteDirectoryAsync(path, false, null, t), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a file, link or tree. Links are removed, never followed. SFTP v3 cannot open a folder without
    /// following links, so the kind is checked again after the listing, which narrows the race but cannot close
    /// it. DEFER(M1-rmrf-race)
    /// </summary>
    public async Task RemoveRecursiveAsync(string path, CancellationToken ct = default)
    {
        if (!(await LstatAsync(path, ct).ConfigureAwait(false)).IsDirectory) { await RemoveFileAsync(path, ct).ConfigureAwait(false); return; }
        var children = await ListAsync(path, ct).ConfigureAwait(false);
        if (await FindAsync(path, ct).ConfigureAwait(false) is not { IsDirectory: true })
            throw MacScpException.Local($"{path} changed while it was being deleted. Stopped.");
        if (children.FirstOrDefault(c => !CanSend(c.Name)) is { } unreachable)   // Before anything in the folder is gone, because the folder itself has to stay.
            throw MacScpException.Local($"{path} was not deleted, because the name \"{unreachable.Name}\" in it has letters that are not UTF-8, and MacSCP cannot reach that file. Delete the folder on the server with another program.");
        foreach (var child in children) await RemoveRecursiveAsync(PosixPath.Join(path, child.Name), ct).ConfigureAwait(false);
        await RemoveDirectoryAsync(path, ct).ConfigureAwait(false);
    }
}
