using System.Security.Cryptography;
using System.Text;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Sync;

public enum SyncDirection { ToServer, ToThisPc, Both }
public enum SyncAction
{
    /// <summary>Only told. Nothing can or should be done without the user.</summary>
    Nothing,
    Upload, Download, DeleteOnServer, DeleteHere,
}

/// <param name="Delete">Also offer to delete what exists only on the side that is written to. Never applies to both ways.</param>
public sealed record SyncOptions(SyncDirection Direction, bool Delete = false, bool Subfolders = true);

/// <param name="Path">Below the two folders, with slashes.</param>
/// <param name="Suggested">Clear enough to be ticked from the start.</param>
/// <param name="LocalFolder">Where the folder around it really was, or would be, when it was read. The same for the server.</param>
public sealed record SyncItem(string Path, SyncAction Action, string Reason, bool Suggested, FileEntry? Here, FileEntry? There, string LocalFolder, string RemoteFolder)
{
    /// <summary>For a folder that would be deleted: what was in it, down to the last file.</summary>
    internal string? Contents { get; init; }
    public bool IsDirectory => (Here ?? There)?.IsDirectory == true;
    // The name each side has. They can differ in upper and lower case.
    internal string LocalPath => System.IO.Path.Join(LocalFolder, (Here ?? There)!.Name);
    internal string RemotePath => PosixPath.Join(RemoteFolder, (There ?? Here)!.Name);
}

public static class FolderSync
{
    /// <summary>Two seconds, because FAT and exFAT keep no finer times, and SFTP keeps whole seconds.</summary>
    private static readonly TimeSpan Same = TimeSpan.FromSeconds(2);

    private static int CompareTime(FileEntry a, FileEntry b) => (a.Modified - b.Modified).Duration() <= Same ? 0 : a.Modified.CompareTo(b.Modified);
    private static bool IsSame(FileEntry a, FileEntry b) => a.Size == b.Size && CompareTime(a, b) == 0;

    /// <summary>The names in each folder that are missing in the other or differ there. Folders are only compared by name.</summary>
    public static (IReadOnlyList<string> Here, IReadOnlyList<string> There) Differences(IEnumerable<FileEntry> here, IEnumerable<FileEntry> there)
    {
        List<string> h = [], t = [];
        foreach (var (local, remote) in Pairs(here, there))
        {
            if (local.Count == 1 && remote.Count == 1 && local[0].Kind == remote[0].Kind && (local[0].Kind != FileKind.File || IsSame(local[0], remote[0]))) continue;
            h.AddRange(local.Select(e => e.Name)); t.AddRange(remote.Select(e => e.Name));
        }
        return (h, t);
    }

    // Windows takes "A" and "a" for one name, a server usually does not. So one name here can meet several there.
    private static IEnumerable<(List<FileEntry> Here, List<FileEntry> There)> Pairs(IEnumerable<FileEntry> here, IEnumerable<FileEntry> there)
    {
        var all = new SortedDictionary<string, (List<FileEntry> Here, List<FileEntry> There)>(StringComparer.OrdinalIgnoreCase);
        (List<FileEntry> Here, List<FileEntry> There) At(string name) => all.TryGetValue(name, out var p) ? p : all[name] = ([], []);
        foreach (var e in here) if (!IsPart(e)) At(e.Name).Here.Add(e);
        foreach (var e in there) if (!IsPart(e)) At(e.Name).There.Add(e);
        return all.Values;
    }

    private static bool IsPart(FileEntry e) => e.Name.EndsWith(SftpSession.PartSuffix, StringComparison.Ordinal);

    /// <summary>Compares two folders. Reads only. Links are not followed, so it always ends.</summary>
    /// <param name="progress">Gets the folder that is being read.</param>
    public static async Task<IReadOnlyList<SyncItem>> CompareAsync(LocalSource local, IFileSource remote, string localFolder, string remoteFolder, SyncOptions options, Action<string>? progress = null, CancellationToken ct = default)
    {
        var result = new List<SyncItem>();
        var open = new Stack<(string Local, string Remote, string Path)>();   // Both where they really are.
        open.Push((await local.RealFolderAsync(localFolder, ct).ConfigureAwait(false), await remote.RealFolderAsync(remoteFolder, ct).ConfigureAwait(false), ""));
        while (open.TryPop(out var at))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(at.Path);
            var (here, there) = (at.Local, at.Remote);
            IReadOnlyList<FileEntry> l, r; int hidden;
            try
            {
                l = await local.ListAsync(Plain(here), ct).ConfigureAwait(false);
                (r, hidden) = await remote.ListCountingAsync(there, ct).ConfigureAwait(false);
                // Asked after reading, because it was a folder and no link when its parent was read.
                if (await local.RealFolderAsync(Plain(here), ct).ConfigureAwait(false) != here || await remote.RealFolderAsync(there, ct).ConfigureAwait(false) != there) throw MacScpException.Local("the folder was replaced by a link");
            }
            // A folder that cannot be read is not an empty one: nothing in it is copied or deleted.
            catch (MacScpException e) when (at.Path.Length > 0 && e.Kind is ErrorKind.PermissionDenied or ErrorKind.NoSuchFile or ErrorKind.Local)
            {
                var dir = new FileEntry(PosixPath.LastComponent(at.Path), FileKind.Directory, 0, default);
                result.Add(new(at.Path, SyncAction.Nothing, "cannot be compared: " + e.Message, false, dir, dir, at.Local, at.Remote));
                continue;
            }
            if (hidden > 0) result.Add(new(at.Path, SyncAction.Nothing, $"{hidden:N0} on the server left out, because of characters in the name that cannot be used", false, null, null, here, there));
            foreach (var (h, t) in Pairs(l, r))
            {
                var name = (t.Count > 0 ? t : h)[0].Name;
                var path = at.Path.Length == 0 ? name : at.Path + "/" + name;
                FileEntry? a = h.Count > 0 ? h[0] : null, b = t.Count > 0 ? t[0] : null;
                if (h.Count > 1 || t.Count > 1) { Tell("names that differ only in upper and lower case"); continue; }
                if ((a ?? b)!.Kind is FileKind.Symlink or FileKind.Other || b?.Kind is FileKind.Symlink or FileKind.Other) { Tell("a link or special file, left alone"); continue; }
                if (a is not null && b is not null)
                {
                    if (a.IsDirectory != b.IsDirectory) Tell("a folder on one side and a file on the other");
                    else if (a.IsDirectory) { if (options.Subfolders) open.Push((System.IO.Path.Join(here, a.Name), PosixPath.Join(there, b.Name), path)); }
                    else if (!IsSame(a, b)) Differs(a, b);
                    continue;
                }
                if ((a ?? b)!.IsDirectory && !options.Subfolders) continue;
                if (b is null)
                {
                    if (options.Direction != SyncDirection.ToThisPc) Add(SyncAction.Upload, "only on this PC", true);
                    else if (options.Delete) await AddDeleteAsync(SyncAction.DeleteHere, "not on the server", true, local, Plain(System.IO.Path.Join(here, a!.Name))).ConfigureAwait(false);
                }
                else if (options.Direction != SyncDirection.ToServer)
                {
                    if (WindowsNames.Problem(b.Name) is { } problem) Tell(problem); else Add(SyncAction.Download, "only on the server", true);
                }
                // A name this PC cannot hold is missing here for that reason alone, which says nothing about whether it is still wanted.
                else if (options.Delete) await AddDeleteAsync(SyncAction.DeleteOnServer, WindowsNames.Problem(b.Name) is { } why ? "not on this PC: " + why : "not on this PC", WindowsNames.Problem(b.Name) is null, remote, PosixPath.Join(there, b.Name)).ConfigureAwait(false);

                async Task AddDeleteAsync(SyncAction action, string reason, bool suggested, IFileSource source, string full)
                {
                    if (!(a ?? b)!.IsDirectory) { Add(action, reason, suggested); return; }
                    progress?.Invoke(path);
                    try { result.Add(new(path, action, reason, suggested, a, b, here, there) { Contents = await ContentsAsync(source, full, ct).ConfigureAwait(false) }); }
                    catch (MacScpException e) when (e.Kind is ErrorKind.PermissionDenied or ErrorKind.NoSuchFile or ErrorKind.Local) { Tell("cannot be read, so it is not offered for deletion: " + e.Message); }
                }
                void Tell(string reason) => Add(SyncAction.Nothing, reason, false);
                void Add(SyncAction action, string reason, bool suggested) => result.Add(new(path, action, reason, suggested, a, b, here, there));
                void Differs(FileEntry x, FileEntry y)
                {
                    int newer = CompareTime(x, y);
                    var reason = newer > 0 ? "newer on this PC" : newer < 0 ? "newer on the server" : "same time, other size";
                    if (options.Direction == SyncDirection.Both) Add(newer > 0 ? SyncAction.Upload : newer < 0 ? SyncAction.Download : SyncAction.Nothing, reason, newer != 0);
                    else if (options.Direction == SyncDirection.ToServer) Add(SyncAction.Upload, reason, newer > 0);
                    else Add(SyncAction.Download, reason, newer < 0);
                }
            }
        }
        return [.. result.OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The transfers of the chosen items, for <see cref="TransferQueue"/>. A file replaces only the one that was compared.</summary>
    public static IEnumerable<(TransferRequest Request, string? SourceFolder)> Transfers(IEnumerable<SyncItem> items) => items.Where(i => i.Action is SyncAction.Upload or SyncAction.Download).Select(i =>
    {
        bool up = i.Action == SyncAction.Upload;
        var old = up ? i.There : i.Here;
        // The real local folder comes as "\\?\C:\...". The queue wants plain paths.
        return (new TransferRequest(up ? TransferDirection.Upload : TransferDirection.Download, Plain(i.LocalPath), i.RemotePath, i.IsDirectory, Replaces: old is { Kind: FileKind.File } ? FileStamp.Of(old) : null, TargetFolder: up ? i.RemoteFolder : i.LocalFolder), (string?)(up ? i.LocalFolder : i.RemoteFolder));
    });

    // Names, sizes and times of everything below a folder in one number. Links are not followed, so it always ends.
    private static async Task<string> ContentsAsync(IFileSource source, string folder, CancellationToken ct)
    {
        using var sum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var open = new Stack<(string Full, string Below)>([(folder, "")]);
        while (open.TryPop(out var at))
        {
            ct.ThrowIfCancellationRequested();
            var (entries, hidden) = await source.ListCountingAsync(at.Full, ct).ConfigureAwait(false);
            sum.AppendData(Encoding.UTF8.GetBytes($"{at.Below}\0{hidden}\0"));
            foreach (var e in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                // The time of a folder also changes when a program only looks at it with a lock file. What is in it is compared anyway.
                sum.AppendData(Encoding.UTF8.GetBytes($"{e.Name}\0{e.Kind}\0{(e.IsDirectory ? 0 : e.Size)}\0{(e.IsDirectory ? 0 : e.Modified.UtcTicks)}\0"));
                if (e.IsDirectory) open.Push((source.Join(at.Full, e.Name), $"{at.Below}/{e.Name}"));
            }
        }
        return Convert.ToHexString(sum.GetHashAndReset());
    }

    private static string Plain(string path) => path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..] : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

    /// <summary>Deletes one chosen item, if it is still what was compared.</summary>
    public static async Task DeleteAsync(SyncItem item, LocalSource local, IFileSource remote, CancellationToken ct = default)
    {
        bool here = item.Action == SyncAction.DeleteHere;
        if (!here && item.Action != SyncAction.DeleteOnServer) throw new ArgumentException("Not a deletion", nameof(item));
        IFileSource source = here ? local : remote;
        string folder = here ? Plain(item.LocalFolder) : item.RemoteFolder, path = here ? Plain(item.LocalPath) : item.RemotePath;
        var (seen, other) = here ? (item.Here!, item.RemotePath) : (item.There!, Plain(item.LocalPath));
        if (await source.RealFolderAsync(folder, ct).ConfigureAwait(false) != (here ? item.LocalFolder : item.RemoteFolder)) throw MacScpException.Local($"{path}: the folder was replaced since the comparison, so nothing was deleted");
        var now = await source.FindAsync(path, ct).ConfigureAwait(false) ?? throw MacScpException.NoSuchFile(path);
        if (now.Kind != seen.Kind || now.Kind == FileKind.File && FileStamp.Of(now) != FileStamp.Of(seen)) throw MacScpException.Local($"{path} changed since the comparison, so it was not deleted");
        if (now.IsDirectory && await ContentsAsync(source, path, ct).ConfigureAwait(false) != item.Contents) throw MacScpException.Local($"{path}: something in it changed since the comparison, so it was not deleted");
        // It goes because the other side does not have it. By now it may.
        if (await (here ? remote : local).FindAsync(other, ct).ConfigureAwait(false) is not null) throw MacScpException.Local($"{path} exists on both sides now, so it was not deleted");
        await (now.IsDirectory ? source.RemoveRecursiveAsync(path, ct) : source.RemoveFileAsync(path, ct)).ConfigureAwait(false);
    }
}
