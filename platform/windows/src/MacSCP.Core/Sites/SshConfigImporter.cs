using System.Text;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Sites;

/// <summary>
/// Turns an OpenSSH client config into one site per plain Host alias. As in ssh, the first value found for a
/// keyword wins across every block that matches, so a trailing "Host *" supplies defaults. Patterns are not
/// sites. Match blocks and Include are left out, with a warning. Passwords are never imported.
/// </summary>
public static class SshConfigImporter
{
    public const string Folder = "Imported from ssh_config";
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");

    private sealed record Block(string[]? Patterns)   // null for Match, which never applies
    {
        public List<(string Key, string Value)> Values { get; } = [];
        public bool AppliesTo(string alias)
        {
            if (Patterns is null || Patterns.Any(p => p[0] == '!' && Glob.IsMatch(p[1..], alias))) return false;
            return Patterns.Any(p => p[0] != '!' && Glob.IsMatch(p, alias));
        }
    }

    public static (IReadOnlyList<Site> Sites, IReadOnlyList<string> Warnings) Parse(string text, string defaultUser)
    {
        var blocks = new List<Block> { new(["*"]) };   // Everything before the first Host line applies to all.
        var warnings = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            if (SplitLine(line) is not var (key, value)) continue;
            switch (key)
            {
                case "host": blocks.Add(new(Tokens(value))); break;
                case "match":
                    blocks.Add(new((string[]?)null));
                    warnings.Add("Skipped a Match block: it depends on conditions at connect time.");
                    break;
                case "include": warnings.Add($"Skipped Include {value}: included files are not read."); break;
                default: blocks[^1].Values.Add((key, value)); break;
            }
        }

        var (sites, jumps) = (new List<Site>(), new List<string>());
        foreach (var alias in blocks.Skip(1).SelectMany(b => b.Patterns ?? []).Where(a => a.AsSpan().IndexOfAny('*', '?') < 0 && a[0] != '!').Distinct())
        {
            string? First(string key) => blocks.Where(b => b.AppliesTo(alias)).SelectMany(b => b.Values).FirstOrDefault(v => v.Key == key).Value;
            var identity = First("identityfile");
            if (identity?.Equals("none", StringComparison.OrdinalIgnoreCase) == true) identity = null;
            var port = First("port");
            var site = new Site
            {
                Name = alias, Folder = Folder, Host = (First("hostname") ?? alias).Replace("%h", alias),
                Port = port is null ? 22 : int.TryParse(port, out int n) ? n : 0,
                Username = First("user") ?? defaultUser,
                Auth = identity is null ? SiteAuth.Agent : SiteAuth.KeyFile, KeyPath = identity,
            };
            if (site.Problem() is { } problem) warnings.Add($"Skipped {alias}: {problem}"); else
            {
                sites.Add(site);
                if (new[] { "proxyjump", "proxycommand" }.Any(k => First(k) is { } way && !way.Equals("none", StringComparison.OrdinalIgnoreCase))) jumps.Add(alias);
            }
        }
        // One line for all: a jump host often stands under "Host *".
        if (jumps.Count > 0) warnings.Insert(0, $"MacSCP connects directly and does not use ProxyJump or ProxyCommand. That concerns {string.Join(", ", jumps.Take(5))}{(jumps.Count > 5 ? $" and {jumps.Count - 5:N0} more" : "")}.");
        return (sites, warnings);
    }

    /// <summary>"Key value", "Key=value" and "Key = value", without comments and surrounding quotes.</summary>
    private static (string Key, string Value)? SplitLine(string line)
    {
        line = line.Trim();
        int end = line.AsSpan().IndexOfAny(" \t=");
        if (line.StartsWith('#') || end <= 0) return null;
        var rest = line[end..].TrimStart();
        if (rest.StartsWith('=')) rest = rest[1..].TrimStart();
        bool quoted = false;
        for (int i = 0; i < rest.Length; i++)
        {
            if (rest[i] == '"') quoted = !quoted;
            else if (rest[i] == '#' && !quoted && i > 0 && rest[i - 1] is ' ' or '\t') { rest = rest[..i]; break; }
        }
        var key = line[..end].ToLowerInvariant();
        rest = rest.Trim();
        // Host holds a list whose items carry their own quotes. For the rest the quotes are around the value.
        if (key != "host") rest = rest.Replace("\"", "");
        return rest.Length == 0 ? null : (key, rest);
    }

    private static string[] Tokens(string value)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;
        foreach (char c in value + " ")
        {
            if (c == '"') quoted = !quoted;
            else if (c is ' ' or '\t' && !quoted) { if (current.Length > 0) result.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        return [.. result];
    }
}
