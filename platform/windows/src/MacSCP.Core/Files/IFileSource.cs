namespace MacSCP.Core.Files;

/// <summary>
/// What both panes and the transfer engine see. Paths are in the source's own style (Windows or POSIX), so
/// joining and splitting goes through the source. Errors are <see cref="MacScpException"/> for both sides.
/// </summary>
public interface IFileSource
{
    string DisplayName { get; }
    string Join(string directory, string name);
    string Parent(string path);
    string LastComponent(string path);
    Task<string> HomeDirectoryAsync(CancellationToken ct = default);
    Task<IReadOnlyList<FileEntry>> ListAsync(string path, CancellationToken ct = default);
    /// <summary>Never follows a final link. Null when nothing is there.</summary>
    Task<FileEntry?> FindAsync(string path, CancellationToken ct = default);
    Task MakeDirectoryAsync(string path, CancellationToken ct = default);
    Task RemoveFileAsync(string path, CancellationToken ct = default);
    /// <summary>Deletes a tree without following links. Refuses paths that the delete guard rejects.</summary>
    Task RemoveRecursiveAsync(string path, CancellationToken ct = default);
    /// <summary>Fails with AlreadyExists when the new name is taken. Never overwrites.</summary>
    Task RenameAsync(string from, string to, CancellationToken ct = default);
}
