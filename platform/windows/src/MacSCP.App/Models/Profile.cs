using System.IO;
using System.Text.Json;
using MacSCP.Core.Sftp;
using MacSCP.Core.Sites;

namespace MacSCP.App.Models;

/// <summary>What the app remembers between runs, apart from sites.</summary>
public sealed record AppState
{
    public double Left { get; init; } = double.NaN;
    public double Top { get; init; } = double.NaN;
    public double Width { get; init; } = 1180;
    public double Height { get; init; } = 760;
    public bool Maximized { get; init; }
    public bool ShowHidden { get; init; } = true;
    public string LocalFolder { get; init; } = "";
    /// <summary>The program that edits files. Empty until the user has chosen one.</summary>
    public string Editor { get; init; } = "";
}

/// <summary>
/// Where settings, sites and secrets live. "MacSCP.exe --profile FOLDER" keeps all of it apart, for a second set
/// of sites and for tests.
/// </summary>
public sealed class Profile
{
    private readonly string _statePath;

    public Profile(string? folder = null)
    {
        Folder = folder is null ? Path.GetDirectoryName(SiteStore.DefaultPath)! : Path.GetFullPath(folder);
        KnownHosts = folder is null ? Core.Sftp.KnownHosts.DefaultPath : Path.Combine(Folder, "known_hosts");
        SystemKnownHosts = folder is null ? Core.Sftp.KnownHosts.SystemPath : null;
        _statePath = Path.Combine(Folder, "state.json");
        EditRoot = folder is null ? Core.Editing.EditFolder.DefaultRoot : Path.Combine(Folder, "edit");
        Secrets = new CredentialManagerStore(folder is null ? "MacSCP" : $"MacSCP {Folder}");
        Sites = new SiteStore(Path.Combine(Folder, "sites.json"), Secrets);
    }

    public string Folder { get; }
    public string KnownHosts { get; }
    public string? SystemKnownHosts { get; }
    /// <summary>Where the copies of files that are being edited are.</summary>
    public string EditRoot { get; }
    public ISecretStore Secrets { get; }
    public SiteStore Sites { get; }
    /// <summary>Host keys that were trusted once, for all tabs until the app closes.</summary>
    internal System.Collections.Concurrent.ConcurrentDictionary<HostKeyInfo, bool> Trusted { get; } = new();

    // Losing the window position is no reason to bother anyone, so both ways fail quietly.
    public AppState LoadState()
    {
        try { return JsonSerializer.Deserialize<AppState>(File.ReadAllText(_statePath), Options) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void SaveState(AppState state)
    {
        try { Directory.CreateDirectory(Folder); File.WriteAllText(_statePath, JsonSerializer.Serialize(state, Options)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static readonly JsonSerializerOptions Options = new() { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals, WriteIndented = true };
}
