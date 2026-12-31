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
        [.. (await Session.ListAsync(path, ct).ConfigureAwait(false)).Where(e => PosixPath.IsSafeName(e.Name))];

    public Task<FileEntry?> FindAsync(string path, CancellationToken ct = default) => Session.FindAsync(path, ct);
    public Task MakeDirectoryAsync(string path, CancellationToken ct = default) => Session.MakeDirectoryAsync(path, ct);
    public Task RemoveFileAsync(string path, CancellationToken ct = default) => Session.RemoveFileAsync(path, ct);
    public Task RenameAsync(string from, string to, CancellationToken ct = default) => Session.RenameAsync(from, to, ct);

    public async Task RemoveRecursiveAsync(string path, CancellationToken ct = default)
    {
        if (!PosixPath.IsDeletable(path, await HomeDirectoryAsync(ct).ConfigureAwait(false))) throw MacScpException.Local($"Refusing to delete {path}");
        await (removeTree ?? Session.RemoveRecursiveAsync)(path, ct).ConfigureAwait(false);
    }
}
