using System.Text.Json.Serialization;
using MacSCP.Core.Sftp;

namespace MacSCP.Core.Sites;

public enum SiteAuth { Password, KeyFile, Agent }

/// <summary>
/// One saved connection. The password or key passphrase is never part of it: that is in the secret store, under
/// <see cref="SecretAccount"/>. The JSON form is the same as in the macOS app, so the file can be copied over.
/// </summary>
public sealed record Site
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }
    /// <summary>Folder in the login tree, "" for the top. Nested folders use "/".</summary>
    public string Folder { get; init; } = "";
    public required string Host { get; init; }
    public int Port { get; init; } = 22;
    public required string Username { get; init; }
    public SiteAuth Auth { get; init; } = SiteAuth.Agent;
    /// <summary>Private key for KeyFile. A leading "~" is the profile folder.</summary>
    public string? KeyPath { get; init; }
    /// <summary>Where to start on the server. Empty means the home folder.</summary>
    public string RemoteDirectory { get; init; } = "";
    public string LocalDirectory { get; init; } = "";
    public string Notes { get; init; } = "";

    [JsonIgnore] public string SecretAccount => Id.ToString("D").ToUpperInvariant();

    /// <summary>True when a saved secret for one is meant for the other too.</summary>
    public bool IsSameLogin(Site other) => Host == other.Host && Port == other.Port && Username == other.Username && Auth == other.Auth && KeyPath == other.KeyPath;

    /// <summary>The first problem with this site, or null.</summary>
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "The site needs a name.";
        if (Name.Any(char.IsControl)) return "The site name contains a control character.";
        var host = Host.Trim();
        if (host.Length == 0) return "The host is empty.";
        if (host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '@' or '[' or ']')) return "The host contains characters that cannot be in a host name.";
        if (host[0] == '-') return "The host cannot start with a dash.";
        if (Port is < 1 or > 65535) return "The port must be between 1 and 65535.";
        if (string.IsNullOrWhiteSpace(Username)) return "The user name is empty.";
        if (Username.Any(char.IsControl)) return "The user name contains a control character.";
        if (Auth == SiteAuth.KeyFile && string.IsNullOrWhiteSpace(KeyPath)) return "Choose a private key file.";
        if (Folder.Length > 0 && Folder.Split('/').Any(p => p is "" or "." or "..")) return "The folder name is not valid.";
        return null;
    }

    /// <param name="secret">The password, or the key passphrase if the key has one.</param>
    public ConnectionSettings ToConnection(string? secret, IHostKeyPrompter? prompter = null)
    {
        if (Problem() is { } problem) throw MacScpException.Local(problem);
        Authentication authentication = Auth switch
        {
            SiteAuth.Password => string.IsNullOrEmpty(secret) ? throw MacScpException.Local("No password was given.") : new Authentication.Password(secret),
            SiteAuth.KeyFile => new Authentication.KeyFile(ExpandHome(KeyPath!), string.IsNullOrEmpty(secret) ? null : secret),
            _ => new Authentication.Agent(),
        };
        return new(Host.Trim(), Port, Username, authentication) { Prompter = prompter };
    }

    internal static string ExpandHome(string path)
    {
        path = path.Trim();
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith(@"~\", StringComparison.Ordinal))
            path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..];
        return path.Replace('/', '\\');
    }
}
