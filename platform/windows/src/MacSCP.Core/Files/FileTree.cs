using MacSCP.Core.Sftp;

namespace MacSCP.Core.Files;

/// <param name="Unread">Folders that could not be listed, so the rest is a lower limit.</param>
public sealed record TreeSize(long Bytes, int Files, int Folders, int Unread);

/// <summary>Work on everything below a folder. Links are never followed, so it stays inside and always ends.</summary>
public static class FileTree
{
    /// <param name="folder">Where the entries are, without links on the way.</param>
    /// <param name="progress">Told after each folder.</param>
    public static async Task<TreeSize> MeasureAsync(IFileSource source, string folder, IEnumerable<FileEntry> entries, IProgress<TreeSize>? progress = null, CancellationToken ct = default)
    {
        var total = new TreeSize(0, 0, 0, 0);
        var open = new Stack<string>();
        Add(folder, entries);
        while (open.TryPop(out var next))
        {
            ct.ThrowIfCancellationRequested();
            try { Add(next, await source.ListAsync(next, ct).ConfigureAwait(false)); }
            catch (MacScpException e) when (!IsLost(e)) { total = total with { Unread = total.Unread + 1 }; }
            progress?.Report(total);
        }
        return total;

        void Add(string at, IEnumerable<FileEntry> found)
        {
            foreach (var e in found)
            {
                if (e.IsDirectory) { open.Push(source.Join(at, e.Name)); total = total with { Folders = total.Folders + 1 }; }
                else total = total with { Files = total.Files + 1, Bytes = total.Bytes + (e.Kind == FileKind.File ? e.Size : 0) };
            }
        }
    }

    /// <summary>What a folder gets when a whole tree does: who may read it may also open it, or nobody could reach what is inside.</summary>
    public static int FolderMode(int mode) => mode | (mode & 0x124) >> 2;   // octal 444 to 111

    /// <summary>Whether a folder that gets these rights can no longer be listed or entered by its owner, so that what is inside has to come first.</summary>
    public static bool Shuts(int mode) => (FolderMode(mode) & 0x140) != 0x140;   // octal 500

    /// <summary>
    /// Changes the rights of everything in a folder on a server, not of the folder itself. Goes on after a failure.
    /// SFTP v3 changes what a link points at, so each entry is looked at again just before. DEFER(M1-rmrf-race)
    /// </summary>
    /// <returns>How many were changed, and what went wrong with the others.</returns>
    public static async Task<(int Changed, IReadOnlyList<string> Problems)> ChangeRightsAsync(RemoteSource source, string folder, int mode, CancellationToken ct = default)
    {
        var (changed, problems) = (0, new List<string>());
        await InsideAsync(folder).ConfigureAwait(false);
        return (changed, problems);

        async Task InsideAsync(string at)
        {
            IReadOnlyList<FileEntry> entries; int unsafeNames;
            try
            {
                (entries, unsafeNames) = await source.ListCountingAsync(at, ct).ConfigureAwait(false);
                // Listing follows a link that was put in the place of the folder.
                if (await source.FindAsync(at, ct).ConfigureAwait(false) is not { IsDirectory: true }) throw MacScpException.Local($"{at} changed meanwhile and was left alone.");
            }
            catch (MacScpException e) when (!IsLost(e)) { problems.Add(e.Message); return; }
            if (unsafeNames > 0) problems.Add($"{at}: {unsafeNames:N0} left out, because the name contains a line break");
            foreach (var e in entries.Where(e => e.Kind != FileKind.Symlink))
            {
                var path = source.Join(at, e.Name);
                // A folder that its owner can no longer open has to come after what is in it, and one that opens only now before.
                bool first = !Shuts(mode);
                if (!e.IsDirectory) await ChangeAsync(path, e.Kind, mode).ConfigureAwait(false);
                else if (!first) { await InsideAsync(path).ConfigureAwait(false); await ChangeAsync(path, e.Kind, FolderMode(mode)).ConfigureAwait(false); }
                else if (await ChangeAsync(path, e.Kind, FolderMode(mode)).ConfigureAwait(false)) await InsideAsync(path).ConfigureAwait(false);
            }
        }

        async Task<bool> ChangeAsync(string path, FileKind kind, int to)
        {
            try
            {
                if ((await source.FindAsync(path, ct).ConfigureAwait(false))?.Kind != kind) throw MacScpException.Local($"{path} changed meanwhile and was left alone.");
                await source.Session.ChmodAsync(path, to, ct).ConfigureAwait(false);
                changed++;
                return true;
            }
            catch (MacScpException e) when (!IsLost(e)) { problems.Add(e.Message); return false; }
        }
    }

    private static bool IsLost(MacScpException e) => e.Kind is ErrorKind.Ssh or ErrorKind.NotConnected or ErrorKind.ConnectionFailed;
}
