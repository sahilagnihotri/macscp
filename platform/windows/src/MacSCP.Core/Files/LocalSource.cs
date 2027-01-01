namespace MacSCP.Core.Files;

/// <summary>What really deletes on this PC. Tests use a recorder, the app sends to the Recycle Bin.</summary>
public interface ILocalRemover
{
    void RemoveFile(string path);
    /// <summary>Must not follow links inside the tree.</summary>
    void RemoveTree(string path);
}

/// <summary>This PC's own disks. The empty path is the list of drives.</summary>
public sealed class LocalSource(ILocalRemover remover, string? home = null) : IFileSource
{
    public const string Drives = "";
    private readonly string _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public string DisplayName => "This PC";
    public Task<string> HomeDirectoryAsync(CancellationToken ct = default) => Task.FromResult(_home);

    public string Join(string directory, string name) => directory == Drives ? name : Path.Join(directory, name);
    public string Parent(string path) => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? Drives;
    public string LastComponent(string path)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        return name.Length == 0 ? path : name;
    }

    public Task<IReadOnlyList<FileEntry>> ListAsync(string path, CancellationToken ct = default) => RunAsync<IReadOnlyList<FileEntry>>(path, () =>
    {
        if (path == Drives)
            // Asking a network drive whether it is ready can take half a minute when its server is away. Opening it will tell.
            return [.. DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Network || d.IsReady).Select(d => new FileEntry(d.Name, FileKind.Directory, 0, DateTimeOffset.MinValue))];
        var result = new List<FileEntry>();
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false };
        foreach (var item in new DirectoryInfo(Checked(path)).EnumerateFileSystemInfos("*", options))
        {
            ct.ThrowIfCancellationRequested();
            result.Add(Entry(item));
        }
        return result;
    }, ct);

    public Task<FileEntry?> FindAsync(string path, CancellationToken ct = default) => RunAsync(path, () =>
    {
        var file = new FileInfo(Checked(path));
        if ((int)file.Attributes == -1) return null;
        return file.Attributes.HasFlag(FileAttributes.Directory) ? Entry(new DirectoryInfo(path)) : Entry(file);
    }, ct);

    public Task<bool> IsFolderAsync(string path, CancellationToken ct = default) => RunAsync(path, () => path == Drives || Directory.Exists(Checked(path)), ct);

    public Task<string> RealFolderAsync(string path, CancellationToken ct = default) => RunAsync(path, () => NativeFile.RealFolder(Checked(path)), ct);

    public Task RemoveEmptyFolderAsync(string path, CancellationToken ct = default) => RunAsync(path, () =>
    {
        Directory.Delete(Checked(path), recursive: false);
        return true;
    }, ct);

    private static FileEntry Entry(FileSystemInfo item)
    {
        bool folder = item.Attributes.HasFlag(FileAttributes.Directory);
        // LinkTarget is set for symbolic links and junctions, not for other reparse points such as OneDrive files.
        var kind = item.Attributes.HasFlag(FileAttributes.ReparsePoint) && item.LinkTarget is not null ? FileKind.Symlink
                 : folder ? FileKind.Directory : FileKind.File;
        return new(item.Name, kind, item is FileInfo f && kind == FileKind.File ? f.Length : 0, item.LastWriteTimeUtc) { IsHidden = item.Name.StartsWith('.') || item.Attributes.HasFlag(FileAttributes.Hidden) };
    }

    public Task MakeDirectoryAsync(string path, CancellationToken ct = default) => RunAsync(path, () =>
    {
        if (Exists(Checked(path))) throw MacScpException.AlreadyExists(path);
        return Directory.CreateDirectory(path);
    }, ct);

    public Task MakeFileAsync(string path, CancellationToken ct = default) => RunAsync(path, () =>
    {
        if (Exists(Checked(path))) throw MacScpException.AlreadyExists(path);
        new FileStream(path, FileMode.CreateNew).Dispose();
        return true;
    }, ct);

    public Task RemoveFileAsync(string path, CancellationToken ct = default) => RunAsync(path, () =>
    {
        var attributes = new FileInfo(Checked(path)).Attributes;
        if ((int)attributes == -1) throw MacScpException.NoSuchFile(path);
        // A link to a folder is a folder to Windows. Removing it without "recursive" removes only the link.
        if (attributes.HasFlag(FileAttributes.Directory) && attributes.HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(path, recursive: false);
        else if (attributes.HasFlag(FileAttributes.Directory)) throw MacScpException.Local($"{path} is a folder");
        else remover.RemoveFile(path);
        return true;
    }, ct);

    public Task RemoveRecursiveAsync(string path, CancellationToken ct = default, bool namedInFull = false) => RunAsync(path, () =>
    {
        var attributes = (FileAttributes)(-1);
        if (IsDeletable(path, _home)) attributes = new DirectoryInfo(path).Attributes;
        else if (namedInFull && IsTopFolder(path, _home) && Look(path) is var top && IsTopFolderDeletable(path, top, Environment.SystemDirectory)) attributes = top.Attributes;
        else throw MacScpException.Local(
            !IsTopFolder(path, _home) ? $"{path} was not deleted. MacSCP never deletes a whole drive, your own main folders or those of Windows, because a slip there would cost too much. Explorer can delete it."
            : !namedInFull ? $"{path} was not deleted. A folder at the top of a drive can be deleted only in the file list, and no more than 8 at once."
            : $"{path} was not deleted. MacSCP deletes a folder at the top of a drive only on a built-in disk that Windows does not start from, and only when Windows has not marked it as a system folder. Explorer can delete it.");
        if ((int)attributes == -1) throw MacScpException.NoSuchFile(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) && attributes.HasFlag(FileAttributes.Directory)) Directory.Delete(path, recursive: false);
        else if (attributes.HasFlag(FileAttributes.Directory)) remover.RemoveTree(path);
        else remover.RemoveFile(path);
        return true;
    }, ct);

    public Task RenameAsync(string from, string to, CancellationToken ct = default) => RunAsync(from, () =>
    {
        // Changing only the case of a name is a rename too, although the new name then "exists".
        if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase) && Exists(Checked(to))) throw MacScpException.AlreadyExists(to);
        if (WindowsNames.Problem(LastComponent(to)) is { } problem) throw MacScpException.Local($"Cannot use the name \"{LastComponent(to)}\": {problem}");
        var attributes = new FileInfo(Checked(from)).Attributes;
        if ((int)attributes == -1) throw MacScpException.NoSuchFile(from);
        if (attributes.HasFlag(FileAttributes.Directory)) Directory.Move(from, to); else File.Move(from, to, overwrite: false);
        return true;
    }, ct);

    private static bool Exists(string path) => (int)new FileInfo(path).Attributes != -1;

    // Windows drops a dot or space at the end of a name, so "x." would act on "x". Linux tools can create such names here.
    private static string Checked(string path) =>
        !Path.IsPathFullyQualified(path) ? throw MacScpException.Local($"{path} is not a full path")
        : path.Split('\\', '/').Any(n => n.Length > 0 && n[^1] is '.' or ' ') ? throw MacScpException.Local($"{path}: a name that ends with a dot or a space means another file to Windows, so it is left alone")
        : path;

    /// <summary>
    /// Whether a recursive delete may start here. Refuses anything that is not a full, normalised path at least
    /// two folders deep, the profile folder and its parents, and the system folders. Same purpose as
    /// <see cref="PosixPath.IsDeletable"/>.
    /// </summary>
    public static bool IsDeletable(string path, string home) => IsAllowed(path, home, top: false);

    /// <summary>A folder directly below a drive such as D:\, and none of the user's own. Only the text is looked at.</summary>
    internal static bool IsTopFolder(string path, string home) => IsAllowed(path, home, top: true);

    /// <summary>What Windows knows about a folder directly below a drive.</summary>
    /// <param name="RealPath">With every link resolved. A drive can be another name for a folder or a share.</param>
    internal sealed record TopFolder(FileAttributes Attributes, DriveType Drive, string RealPath);

    /// <summary>Replaced in tests, which never touch the top of a real drive.</summary>
    internal Func<string, TopFolder> Look { get; init; } = path =>
        new(new DirectoryInfo(path).Attributes, new DriveInfo(path).DriveType, NativeFile.RealFolder(path));

    /// <summary>Only a fixed disk surely has a Recycle Bin, and everything at the top of the drive of Windows can matter to Windows.</summary>
    internal static bool IsTopFolderDeletable(string path, TopFolder found, string systemFolder)
    {
        var plain = Path.TrimEndingDirectorySeparator(path);
        return found.Drive == DriveType.Fixed && (int)found.Attributes != -1 && !found.Attributes.HasFlag(FileAttributes.System)
            && string.Equals(found.RealPath, @"\\?\" + plain, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Path.GetPathRoot(plain), Path.GetPathRoot(systemFolder), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAllowed(string path, string home, bool top)
    {
        if (!Path.IsPathFullyQualified(path) || path.Contains('\0') || path.Contains('/')) return false;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) return false;
        var target = Path.TrimEndingDirectorySeparator(path);
        // GetFullPath resolves "..", double separators and trailing dots. If that changes anything, the path is
        // not what it looks like.
        if (!string.Equals(Path.GetFullPath(target), target, StringComparison.Ordinal)) return false;
        var root = Path.GetPathRoot(target)!;
        var below = target[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (top ? below.Length != 1 || root.Length != 3 : below.Length < 2) return false;
        string[] roots = [home, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)];
        if (roots.Any(r => r.Length > 0 && IsSameOrInside(r, target))) return false;
        return !IsSameOrInside(target, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
    }

    private static bool IsSameOrInside(string path, string folder)
    {
        path = Path.TrimEndingDirectorySeparator(path);
        return path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static Task<T> RunAsync<T>(string path, Func<T> action, CancellationToken ct) => Task.Run(() =>
    {
        try { return action(); }
        catch (Exception e) when (Map(e, path) is { } mapped) { throw mapped; }
    }, ct);

    private static MacScpException? Map(Exception e, string path) => e switch
    {
        MacScpException or OperationCanceledException => null,
        FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException => MacScpException.NoSuchFile(path),
        UnauthorizedAccessException or System.Security.SecurityException => MacScpException.PermissionDenied(path),
        IOException or ArgumentException or NotSupportedException => MacScpException.Local($"{path}: {e.Message}", e),
        _ => null,
    };
}

/// <summary>Deletes for good. .NET removes links inside the tree as links.</summary>
public sealed class PermanentRemover : ILocalRemover
{
    public void RemoveFile(string path) => File.Delete(path);
    public void RemoveTree(string path) => Directory.Delete(path, recursive: true);
}
