namespace MacSCP.Core.Files;

public enum FileKind { File, Directory, Symlink, Other }

/// <summary>One row in a pane, the same shape for the local disk and for a server.</summary>
/// <param name="Permissions">Permission bits only (octal 7777). Zero for local files, Windows has none.</param>
public sealed record FileEntry(string Name, FileKind Kind, long Size, DateTimeOffset Modified, int Permissions = 0, (int Uid, int Gid)? Owner = null)
{
    /// <summary>The name begins with a dot, or Windows has the file marked as hidden.</summary>
    public bool IsHidden { get; init; } = Name.StartsWith('.');
    public bool IsDirectory => Kind == FileKind.Directory;
}
