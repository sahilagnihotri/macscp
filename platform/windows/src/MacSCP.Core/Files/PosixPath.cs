namespace MacSCP.Core.Files;

/// <summary>Path rules for the server side.</summary>
public static class PosixPath
{
    public static string Join(string directory, string name) =>
        directory.Length == 0 ? name : directory.EndsWith('/') ? directory + name : directory + "/" + name;

    /// <summary>"/a/b" gives "/a", "/a" gives "/", "/" gives "/".</summary>
    public static string Parent(string path)
    {
        var p = Trim(path);
        int slash = p.LastIndexOf('/');
        return slash < 0 ? "." : slash == 0 ? "/" : p[..slash];
    }

    public static string LastComponent(string path)
    {
        var p = Trim(path);
        return p == "/" ? "/" : p[(p.LastIndexOf('/') + 1)..];
    }

    private static string Trim(string path) => path.Length > 1 && path.EndsWith('/') ? path[..^1] : path;

    /// <summary>
    /// A single path component: not empty, not "." or "..", no slash, NUL or line break. Names that fail this
    /// are never joined onto a path.
    /// </summary>
    public static bool IsSafeName(string name) =>
        name.Length > 0 && name is not ("." or "..") && name.AsSpan().IndexOfAny("/\0\n\r") < 0;

    /// <summary>
    /// Whether a recursive delete may start at <paramref name="path"/>. Refuses anything that is not absolute
    /// and normalised, the root, top level folders, the home folder and its parents. A last line of defence
    /// against a bug that builds the wrong path, not a substitute for the confirmation in the UI.
    /// </summary>
    public static bool IsDeletable(string path, string home)
    {
        if (!path.StartsWith('/') || path.Contains('\0')) return false;
        var parts = Trim(path)[1..].Split('/');
        if (parts.Length < 2 || parts.Any(p => p is "" or "." or "..")) return false;
        var target = "/" + string.Join('/', parts);
        var homeNormalised = "/" + string.Join('/', home.Split('/', StringSplitOptions.RemoveEmptyEntries));
        return target != homeNormalised && !homeNormalised.StartsWith(target + "/", StringComparison.Ordinal);
    }

    /// <summary>"/a", and nothing that only looks like it.</summary>
    public static bool IsDirectlyBelowRoot(string path)
    {
        var name = LastComponent(path);
        return IsSafeName(name) && (path == "/" + name || path == "/" + name + "/");
    }

    private static readonly string[] OfASystem = ["etc", "usr", "bin", "var", "proc"];

    /// <summary>
    /// Whether "/" belongs to the user alone, as on a server that shows them only their own folder. Then a folder directly below it is
    /// no folder of the system. Servers on Windows can show their drives there, which are not the user's own either.
    /// </summary>
    /// <param name="home">The folder after the login.</param>
    /// <param name="names">Everything in "/".</param>
    public static bool IsRootOfUser(string home, IEnumerable<string> names) =>
        home == "/" && !names.Any(n => OfASystem.Contains(n, StringComparer.OrdinalIgnoreCase) || IsDrive(n));

    private static bool IsDrive(string name) => name is [>= 'A' and <= 'Z'] || name is [var letter, ':'] && char.IsAsciiLetter(letter);
}
