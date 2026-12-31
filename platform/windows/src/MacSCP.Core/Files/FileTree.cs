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

    /// <summary>
    /// The rights of a folder while what is inside changes: its owner can open it, nobody else can write to it and so
    /// put a link in the place of a file, and otherwise nobody can do more than before and afterwards.
    /// </summary>
    public static int WhileInside(int before, int after) => (before & 0xE00) | (before & after & 0x1ED) | 0x140;   // octal 7000, 755, 500

    /// <summary>
    /// Changes the rights of a folder on a server and of everything in it. Goes on after a failure.
    /// What is special about a folder (octal 7000, such as "new files belong to the group of the folder") is only set for
    /// the folder itself: folders inside keep theirs, and for a file the same bits would mean to run as someone else.
    /// SFTP v3 changes what a link points at, so each entry is looked at again just before. DEFER(M1-rmrf-race)
    /// </summary>
    /// <param name="others">
    /// Also go into folders with another owner than <paramref name="folder"/>. Such an owner can put links into them at any time. A server lets only root
    /// change them, and root can then reach every file, so the user has to be asked first.
    /// </param>
    /// <returns>How many were changed, and what went wrong with the others.</returns>
    public static async Task<(int Changed, IReadOnlyList<string> Problems)> ChangeRightsAsync(RemoteSource source, string folder, int mode, bool others = false, CancellationToken ct = default)
    {
        var (changed, problems) = (0, new List<string>());
        int plain = mode & 0x1FF;
        int? owner = null;
        await FolderAsync(folder, mode & 0xE00).ConfigureAwait(false);
        return (changed, problems);

        async Task FolderAsync(string path, int? special)
        {
            int after = 0;
            if (!await TryAsync(async () =>
            {
                var found = await SameAsync(path, FileKind.Directory).ConfigureAwait(false);
                if ((owner ??= found.Owner?.Uid) != found.Owner?.Uid && !others) throw MacScpException.Local($"{path} belongs to someone else and was left alone with everything in it. To change it, choose that folder itself.");
                int before = found.Permissions;
                after = (special ?? before & 0xE00) | FolderMode(plain);
                // Also when nothing changes: a server refuses it for a folder of someone else, who could put a link in it, and then nothing in it is touched.
                await source.Session.ChmodAsync(path, WhileInside(before, after), ct).ConfigureAwait(false);
            }).ConfigureAwait(false)) return;
            await TryAsync(() => InsideAsync(path)).ConfigureAwait(false);
            await ChangeAsync(path, FileKind.Directory, after).ConfigureAwait(false);
        }

        async Task InsideAsync(string at)
        {
            var (entries, unsafeNames) = await source.ListCountingAsync(at, ct).ConfigureAwait(false);
            await SameAsync(at, FileKind.Directory).ConfigureAwait(false);   // Listing follows a link that was put in the place of the folder.
            if (unsafeNames > 0) problems.Add($"{at}: {unsafeNames:N0} left out, because the name contains a line break");
            foreach (var e in entries.Where(e => e.Kind != FileKind.Symlink))
            {
                var path = source.Join(at, e.Name);
                if (e.IsDirectory) await FolderAsync(path, null).ConfigureAwait(false);
                else await ChangeAsync(path, e.Kind, plain).ConfigureAwait(false);
            }
        }

        Task ChangeAsync(string path, FileKind kind, int to) => TryAsync(async () =>
        {
            await SameAsync(path, kind).ConfigureAwait(false);
            await source.Session.ChmodAsync(path, to, ct).ConfigureAwait(false);
            changed++;
        });

        async Task<FileEntry> SameAsync(string path, FileKind kind) =>
            await source.FindAsync(path, ct).ConfigureAwait(false) is { } e && e.Kind == kind ? e : throw MacScpException.Local($"{path} changed meanwhile and was left alone.");

        async Task<bool> TryAsync(Func<Task> action)
        {
            try { await action().ConfigureAwait(false); return true; }
            catch (MacScpException e) when (!IsLost(e)) { problems.Add(e.Message); return false; }
        }
    }

    private static bool IsLost(MacScpException e) => e.Kind is ErrorKind.Ssh or ErrorKind.NotConnected or ErrorKind.ConnectionFailed;
}
