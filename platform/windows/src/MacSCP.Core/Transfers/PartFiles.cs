using MacSCP.Core.Files;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Transfers;

/// <summary>
/// The part files in the folders that a queue writes to, to find the one that an older version of a source has left.
/// The id in the name of a part file has two halves: which source goes to which target, and which version of the source
/// it is. So a file with our first half and another second half is one of ours, for this very target, that nothing can continue.
/// Before that the id had 12 characters for everything, and at first there was none. Such a file can be anybody's, so the
/// user is told about it and it stays.
/// </summary>
internal sealed class PartFiles
{
    internal const int PairLength = 12, VersionLength = 8;
    private const int End = 8 + 12;   // The second half and SftpSession.PartSuffix.

    private readonly Lock _lock = new();
    // By folder, and there by everything in the name before the second half. Each folder is read once for each queue.
    private readonly Dictionary<string, Dictionary<string, HashSet<string>>> _folders = [];
    // Those with a name from before, by folder. Each is told about once.
    private readonly Dictionary<string, List<string>> _before = [];

    /// <summary>Which part files an older version of the same source has left at the same target.</summary>
    public async Task<IReadOnlyList<string>> OlderAsync(IFileSource target, string part, CancellationToken ct)
    {
        string folder = target.Parent(part), key = Key(target, folder), mine = target.LastComponent(part);
        bool read;
        lock (_lock) read = _folders.ContainsKey(key);
        if (!read)
        {
            IReadOnlyList<FileEntry> found = [];
            // Someone may be allowed to write to a folder and not to read it. Then nothing is known, and nothing is removed.
            try { found = await target.ListAsync(folder, ct).ConfigureAwait(false); }
            catch (MacScpException e) when (e.Kind is ErrorKind.PermissionDenied or ErrorKind.NoSuchFile or ErrorKind.Local or ErrorKind.Sftp) { }
            lock (_lock)
            {
                if (_folders.TryAdd(key, [])) _before[key] = [.. found.Where(e => !IsPart(e.Name) && e.Name.EndsWith(SftpSession.PartSuffix, StringComparison.Ordinal)).Select(e => e.Name)];
                foreach (var e in found) if (e.Kind == FileKind.File && IsPart(e.Name)) Add(_folders[key], e.Name);
            }
        }
        lock (_lock)
        {
            Add(_folders[key], mine);   // This one may be the old one the next time.
            return [.. _folders[key][mine[..^End]].Where(n => n != mine).Select(n => target.Join(folder, n))];
        }
    }

    /// <summary>The part files beside this target that have a name from before. Only the first call gets them.</summary>
    public IReadOnlyList<string> TakeFromBefore(IFileSource target, string to)
    {
        string folder = target.Parent(to);
        lock (_lock)
        {
            if (!_before.TryGetValue(Key(target, folder), out var names)) return [];
            var mine = names.FindAll(n => IsFromBefore(target, to, n));
            names.RemoveAll(mine.Contains);
            return [.. mine.Order(StringComparer.Ordinal).Select(n => target.Join(folder, n))];
        }
    }

    public void Forget(IFileSource target, string part)
    {
        var name = target.LastComponent(part);
        lock (_lock)
            if (_folders.TryGetValue(Key(target, target.Parent(part)), out var parts) && parts.TryGetValue(name[..^End], out var names) && names.Remove(name) && names.Count == 0)
                parts.Remove(name[..^End]);
    }

    private static string Key(IFileSource target, string folder) => (target is LocalSource ? "here " : "there ") + folder;
    private static void Add(Dictionary<string, HashSet<string>> parts, string name)
    {
        if (!parts.TryGetValue(name[..^End], out var names)) parts.Add(name[..^End], names = []);
        names.Add(name);
    }

    private static bool IsFromBefore(IFileSource target, string to, string name)
    {
        if (name == target.LastComponent(SftpSession.PartPath(to))) return true;
        int id = name.Length - SftpSession.PartSuffix.Length - PairLength;
        // A long name was cut, so the name is made again and compared.
        return id > 1 && name.AsSpan(id, PairLength).IndexOfAnyExcept("0123456789abcdef") < 0 && name == target.LastComponent(SftpSession.PartPath(to, name.Substring(id, PairLength)));
    }

    internal static bool IsPart(string name) =>
        name.Length > PairLength + End && name.EndsWith(SftpSession.PartSuffix, StringComparison.Ordinal) && name[^(PairLength + End + 1)] == '.'
        && name.AsSpan(name.Length - PairLength - End, PairLength + VersionLength).IndexOfAnyExcept("0123456789abcdef") < 0;
}
