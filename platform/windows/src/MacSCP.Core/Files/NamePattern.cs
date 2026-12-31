using MacSCP.Core.Sftp;

namespace MacSCP.Core.Files;

/// <summary>"*.txt; notes?.*" as people type it to select files. Upper and lower case are the same. A pattern that ends in a slash is for folders.</summary>
public sealed class NamePattern
{
    private readonly (string Glob, bool Folders)[] _parts;

    public NamePattern(string text) => _parts = [.. text.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(p =>
    {
        bool folders = p[^1] is '/' or '\\';
        p = p.TrimEnd('/', '\\').ToUpperInvariant();
        return (p == "*.*" ? "*" : p, folders);   // To Windows users that means all files, also those without a dot.
    }).Where(p => p.Item1.Length > 0)];

    public bool IsEmpty => _parts.Length == 0;
    public bool Matches(FileEntry entry) => _parts.Any(p => p.Folders == entry.IsDirectory && Glob.IsMatch(p.Glob, entry.Name.ToUpperInvariant()));
}
