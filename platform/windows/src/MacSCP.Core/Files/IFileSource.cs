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
    /// <summary>Like <see cref="ListAsync"/>, and how many entries were left out because their names cannot be used safely.</summary>
    async Task<(IReadOnlyList<FileEntry> Entries, int Hidden)> ListCountingAsync(string path, CancellationToken ct = default) => (await ListAsync(path, ct).ConfigureAwait(false), 0);
    /// <summary>Where a folder really is, with every link on the way resolved.</summary>
    Task<string> RealFolderAsync(string path, CancellationToken ct = default);
    /// <summary>Follows links. False when nothing is there or a link leads nowhere.</summary>
    Task<bool> IsFolderAsync(string path, CancellationToken ct = default);
    /// <summary>Never follows a final link. Null when nothing is there.</summary>
    Task<FileEntry?> FindAsync(string path, CancellationToken ct = default);
    Task MakeDirectoryAsync(string path, CancellationToken ct = default);
    /// <summary>Creates an empty file. Fails with AlreadyExists when the name is taken.</summary>
    Task MakeFileAsync(string path, CancellationToken ct = default);
    Task RemoveFileAsync(string path, CancellationToken ct = default);
    /// <summary>Fails when the folder has anything in it.</summary>
    Task RemoveEmptyFolderAsync(string path, CancellationToken ct = default);
    /// <summary>Deletes a tree without following links. Refuses paths that the delete guard rejects.</summary>
    /// <param name="namedInFull">The user agreed to this very path, so a folder directly below a root may go too, where that is safe.</param>
    Task RemoveRecursiveAsync(string path, CancellationToken ct = default, bool namedInFull = false);
    /// <summary>Fails with AlreadyExists when the new name is taken. Never overwrites.</summary>
    Task RenameAsync(string from, string to, CancellationToken ct = default);
}
