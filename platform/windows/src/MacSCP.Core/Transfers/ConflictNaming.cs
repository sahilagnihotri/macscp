namespace MacSCP.Core.Transfers;

/// <summary>"Keep both": report.pdf becomes report (2).pdf, archive.tar.gz becomes archive (2).tar.gz.</summary>
public static class ConflictNaming
{
    private static readonly string[] DoubleExtensions = [".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst"];

    public static string Candidate(string name, int number)
    {
        int cut = DoubleExtensions.FirstOrDefault(x => name.Length > x.Length && name.EndsWith(x, StringComparison.OrdinalIgnoreCase)) is { } d
            ? name.Length - d.Length : name.LastIndexOf('.');
        // A leading dot (.bashrc) and a trailing one do not start an extension.
        if (cut <= 0 || cut == name.Length - 1) cut = name.Length;
        return $"{name[..cut]} ({number}){name[cut..]}";
    }

    public static async Task<string> UniqueNameAsync(string name, Func<string, Task<bool>> exists)
    {
        for (int n = 2; n < 1002; n++)
            if (Candidate(name, n) is var candidate && !await exists(candidate).ConfigureAwait(false)) return candidate;
        throw MacScpException.Local($"No free name found for {name}");
    }
}
