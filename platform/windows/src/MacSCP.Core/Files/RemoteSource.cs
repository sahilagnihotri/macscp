using MacSCP.Core.Sftp;

namespace MacSCP.Core.Files;

/// <summary>A connected session as a pane. Closing the session is up to its owner.</summary>
/// <param name="removeTree">Replaces the recursive delete, so tests can feed dangerous paths to a recorder.</param>
public sealed class RemoteSource(SftpSession session, string displayName, Func<string, CancellationToken, Task>? removeTree = null) : IFileSource
{
    public SftpSession Session { get; } = session;
    public string DisplayName { get; } = displayName;
    public string Join(string directory, string name) => PosixPath.Join(directory, name);
    public string Parent(string path) => PosixPath.Parent(path);
    public string LastComponent(string path) => PosixPath.LastComponent(path);
    public Task<string> HomeDirectoryAsync(CancellationToken ct = default) => Session.RealPathAsync(".", ct);

    /// <summary>Names that are not one safe path component are left out, so they can never be joined onto a path.</summary>
    public async Task<IReadOnlyList<FileEntry>> ListAsync(string path, CancellationToken ct = default) =>
        (await ListCountingAsync(path, ct).ConfigureAwait(false)).Entries;

    public async Task<(IReadOnlyList<FileEntry> Entries, int Hidden)> ListCountingAsync(string path, CancellationToken ct = default)
    {
        var all = await Session.ListAsync(path, ct).ConfigureAwait(false);
        List<FileEntry> safe = [.. all.Where(e => PosixPath.IsSafeName(e.Name))];
        return (safe, all.Count - safe.Count);
    }

    public async Task<bool> IsFolderAsync(string path, CancellationToken ct = default)
    {
        try { return (await Session.StatAsync(path, ct).ConfigureAwait(false)).IsDirectory; }
        catch (MacScpException e) when (e.Kind is ErrorKind.NoSuchFile) { return false; }
    }

    public Task<string> RealFolderAsync(string path, CancellationToken ct = default) => Session.RealPathAsync(path, ct);
    public Task RemoveEmptyFolderAsync(string path, CancellationToken ct = default) => Session.RemoveDirectoryAsync(path, ct);

    public Task<FileEntry?> FindAsync(string path, CancellationToken ct = default) => Session.FindAsync(path, ct);
    public Task MakeDirectoryAsync(string path, CancellationToken ct = default) => Session.MakeDirectoryAsync(path, ct);
    public Task MakeFileAsync(string path, CancellationToken ct = default) => Session.TouchAsync(path, ct);
    public Task RemoveFileAsync(string path, CancellationToken ct = default) => Session.RemoveFileAsync(path, ct);
    public Task RenameAsync(string from, string to, CancellationToken ct = default) => Session.RenameAsync(from, to, ct);

    public async Task RemoveRecursiveAsync(string path, CancellationToken ct = default)
    {
        if (!PosixPath.IsDeletable(path, await HomeDirectoryAsync(ct).ConfigureAwait(false))) throw MacScpException.Local($"{path} was not deleted. MacSCP never deletes a folder directly below the root of a server, the home folder or a folder above it, because a slip there would cost too much. What is inside can be deleted.");
        await (removeTree ?? Session.RemoveRecursiveAsync)(path, ct).ConfigureAwait(false);
    }
}
