using System.Security.Cryptography;
using System.Text;

namespace MacSCP.Core.Sftp;

public enum HostKeyStatus { Trusted, Unknown, Changed, Revoked }

/// <summary>
/// Reads and extends an OpenSSH known_hosts file. It fails closed: a file that cannot be read is an error, and
/// any line that names the host, in any form, without holding the offered key means "changed", never "unknown".
/// </summary>
public static class KnownHosts
{
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts");
    public static string SystemPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ssh", "ssh_known_hosts");

    /// <summary>The name OpenSSH records: a bare host for port 22, otherwise "[host]:port".</summary>
    public static string RecordedName(string host, int port) =>
        port == 22 ? host.ToLowerInvariant() : $"[{host.ToLowerInvariant()}]:{port}";

    public static HostKeyStatus Check(IEnumerable<string> files, string host, int port, string keyType, string keyBase64)
    {
        var name = RecordedName(host, port);
        bool named = false, trusted = false;
        foreach (var file in files)
        {
            string[] lines;
            try { lines = File.ReadAllLines(file); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { continue; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw MacScpException.Local($"Cannot read {file}, so the server's key cannot be checked: {e.Message}", e);
            }
            foreach (var line in lines)
            {
                var fields = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 0 || fields[0][0] == '#') continue;
                string? marker = fields[0][0] == '@' ? fields[0] : null;
                if (marker is not null) fields = fields[1..];
                if (fields.Length == 0 || !NamesHost(fields[0], name)) continue;
                bool sameKey = fields.Length >= 3 && fields[1] == keyType && fields[2] == keyBase64;
                if (marker == "@revoked")
                {
                    if (sameKey) return HostKeyStatus.Revoked;
                    continue;   // Another key of this host was revoked. That says nothing about this one.
                }
                named = true;
                trusted |= marker is null && sameKey;
            }
        }
        return trusted ? HostKeyStatus.Trusted : named ? HostKeyStatus.Changed : HostKeyStatus.Unknown;
    }

    private static bool NamesHost(string field, string name)
    {
        if (field.StartsWith("|1|", StringComparison.Ordinal))
        {
            var parts = field.Split('|');
            if (parts.Length != 4) return false;
            try
            {
                var expected = Convert.FromBase64String(parts[3]);
                // known_hosts defines hashed names as HMAC-SHA1. It hides names, it does not protect the key.
                return CryptographicOperations.FixedTimeEquals(HMACSHA1.HashData(Convert.FromBase64String(parts[2]), Encoding.UTF8.GetBytes(name)), expected);
            }
            catch (FormatException) { return false; }
        }
        bool match = false;
        foreach (var raw in field.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var pattern = raw.ToLowerInvariant();
            if (pattern[0] == '!') { if (Glob.IsMatch(pattern[1..], name)) return false; }
            else match |= Glob.IsMatch(pattern, name);
        }
        return match;
    }

    public static void Add(string file, string host, int port, string keyType, string keyBase64)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            using var stream = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            var text = $"{RecordedName(host, port)} {keyType} {keyBase64}\n";
            if (stream.Length > 0)
            {
                stream.Seek(-1, SeekOrigin.End);
                if (stream.ReadByte() != '\n') text = "\n" + text;
            }
            stream.Write(Encoding.UTF8.GetBytes(text));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw MacScpException.Local($"Cannot save the server's key in {file}: {e.Message}", e);
        }
    }
}

/// <summary>"*" matches any run, "?" one character, as in ssh. Case sensitive.</summary>
public static class Glob
{
    public static bool IsMatch(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
            else if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t])) { p++; t++; }
            else if (star >= 0) { p = star + 1; t = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}
