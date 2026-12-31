using System.Collections.ObjectModel;
using System.IO;
using MacSCP.Core;
using MacSCP.Core.Sites;

namespace MacSCP.App.Models;

/// <summary>A folder or a site in the tree of the login window.</summary>
public sealed class SiteNode(string name, Site? site) : Observable
{
    public string Name { get; } = name;
    public Site? Site { get; } = site;
    public bool IsFolder => Site is null;
    public ObservableCollection<SiteNode> Children { get; } = [];
    public bool IsExpanded { get; set => Set(ref field, value); } = true;
    public bool IsSelected { get; set => Set(ref field, value); }
    public override string ToString() => Name;
}

/// <summary>The login window: saved sites on the left, the fields of one site on the right.</summary>
public sealed class LoginModel : Observable
{
    private readonly SiteStore _store;
    private readonly IDialogs _dialogs;
    private Site _original = Blank;

    public LoginModel(SiteStore store, IDialogs dialogs)
    {
        (_store, _dialogs) = (store, dialogs);
        Reload(null);
        if (store.RecoveredFrom is { } moved) Notice = $"The saved sites could not be read. The damaged file was kept as {moved}, and the list starts empty.";
    }

    private static Site Blank => new() { Name = "", Host = "", Username = "", Auth = SiteAuth.Password };

    public ObservableCollection<SiteNode> Tree { get; } = [];
    public bool HasSites => Tree.Count > 0;
    public string? Notice { get; private set => Set(ref field, value); }
    public string? Problem { get; private set => Set(ref field, value); }

    // The fields. Every one of them is text the user can edit.
    public string Name { get; set => Set(ref field, value); } = "";
    public string Folder { get; set => Set(ref field, value); } = "";
    public string Host { get; set => Set(ref field, value); } = "";
    public string Port { get; set => Set(ref field, value); } = "22";
    public string Username { get; set => Set(ref field, value); } = "";
    public SiteAuth Auth { get; set { if (Set(ref field, value)) { Raise(nameof(UsesKey)); Raise(nameof(UsesSecret)); Raise(nameof(SecretLabel)); Raise(nameof(SecretHint)); } } } = SiteAuth.Password;
    public string KeyPath { get; set => Set(ref field, value); } = "";
    public string Secret { get; set => Set(ref field, value); } = "";
    public string RemoteDirectory { get; set => Set(ref field, value); } = "";
    public string LocalDirectory { get; set => Set(ref field, value); } = "";

    public bool UsesKey => Auth == SiteAuth.KeyFile;
    public bool UsesSecret => Auth != SiteAuth.Agent;
    public string SecretLabel => Auth == SiteAuth.KeyFile ? "Passphrase" : "Password";
    public bool HasSavedSecret { get; private set { if (Set(ref field, value)) Raise(nameof(SecretHint)); } }
    public string SecretHint => HasSavedSecret && Auth == _original.Auth ? "Saved. Type to replace it."
        : Auth == SiteAuth.KeyFile ? "Leave empty if the key has none." : "Leave empty to be asked.";
    /// <summary>The fields belong to a site that is saved.</summary>
    public bool IsSaved { get; private set => Set(ref field, value); }

    public void New() { Show(Blank, false); foreach (var n in All(Tree)) n.IsSelected = false; }
    public void Choose(SiteNode? node) { if (node?.Site is { } site) Show(site, true); }

    private void Show(Site site, bool saved)
    {
        _original = site;
        IsSaved = saved;
        (Name, Folder, Host, Port, Username, Auth) = (site.Name, site.Folder, site.Host, site.Port.ToString(), site.Username, site.Auth);
        (KeyPath, Secret, RemoteDirectory, LocalDirectory, Problem) = (site.KeyPath ?? "", "", site.RemoteDirectory, site.LocalDirectory, null);
        HasSavedSecret = saved && Attempt(() => !string.IsNullOrEmpty(_store.Secret(site)));
        Raise(nameof(SecretHint));
    }

    /// <summary>The site as typed, or null with <see cref="Problem"/> set.</summary>
    public Site? Read()
    {
        Problem = null;
        var host = Host.Trim();
        var user = Username.Trim();
        // "user@host" and "host:port" are what people paste. An IPv6 address needs brackets to have a port.
        if (host.LastIndexOf('@') is var at and > 0) { if (user.Length == 0) user = host[..at]; host = host[(at + 1)..]; }
        if (host.StartsWith('[') && host.IndexOf(']') is var end and > 1 && (end == host.Length - 1 || host[end + 1] == ':' && int.TryParse(host[(end + 2)..], out _)))
        {
            if (end < host.Length - 1) Port = host[(end + 2)..];
            host = host[1..end];
        }
        else if (host.IndexOf(':') is var colon and > 0 && host.LastIndexOf(':') == colon && int.TryParse(host[(colon + 1)..], out _)) { Port = host[(colon + 1)..]; host = host[..colon]; }
        (Host, Username) = (host, user);
        var site = _original with
        {
            Name = Name.Trim() is { Length: > 0 } n ? n : user.Length > 0 ? $"{user}@{host}" : host, Folder = Folder.Trim().Trim('/'), Host = host,
            Port = int.TryParse(Port.Trim(), out int port) ? port : 0, Username = user, Auth = Auth,
            KeyPath = Auth == SiteAuth.KeyFile ? KeyPath.Trim().Trim('"') : null, RemoteDirectory = RemoteDirectory.Trim(), LocalDirectory = LocalDirectory.Trim(),
        };
        if (host.Length == 0) Problem = "Enter the name or address of the server.";
        else Problem = site.Problem();
        return Problem is null ? site : null;
    }

    /// <summary>What to connect with. A null secret means: look for a saved one, else ask.</summary>
    public (Site Site, string? Secret, bool IsSaved)? Login()
    {
        if (Read() is not { } site) return null;
        // The saved secret belongs to the saved server. Never send it to one that was only typed here.
        bool same = IsSaved && site.IsSameLogin(_original);
        return (site, Secret.Length > 0 ? Secret : null, same);
    }

    public bool Save()
    {
        if (Read() is not { } site) return false;
        string? secret = Secret.Length > 0 ? Secret : null;
        if (!Attempt(() => { if (IsSaved) _store.Update(site, secret); else _store.Add(site, secret); return true; })) return false;
        Reload(site.Id);
        return true;
    }

    public void Delete()
    {
        if (!IsSaved || !_dialogs.Confirm($"Delete the site \"{_original.Name}\"?", "Its saved password is deleted too. Nothing changes on the server.", "Delete", danger: true)) return;
        if (Attempt(() => { _store.Remove(_original.Id); return true; })) { Reload(null); New(); }
    }

    public void Import(string path)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Notice = e is FileNotFoundException or DirectoryNotFoundException ? $"There is no ssh config at {path}." : $"Cannot read {path}: {e.Message}"; return; }
        var (sites, warnings) = SshConfigImporter.Parse(text, Environment.UserName);
        var (added, skipped) = (0, 0);
        if (!Attempt(() => { (added, skipped) = _store.AddImported(sites); return true; })) return;
        Reload(null);
        Notice = string.Join("\n", new[] { $"Imported {Format.Count(added, "site")}." + (skipped > 0 ? $" {skipped} were here already." : "") }.Concat(warnings.Take(5)));
    }

    private bool Attempt(Func<bool> action)
    {
        try { return action(); }
        catch (MacScpException e) { Problem = e.Message; return false; }
    }

    private void Reload(Guid? select)
    {
        IReadOnlyList<Site> sites = [];
        if (!Attempt(() => { sites = _store.All(); return true; })) Notice = Problem;
        Tree.Clear();
        foreach (var site in sites)
        {
            var level = Tree;
            foreach (var part in site.Folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var folder = level.FirstOrDefault(n => n.IsFolder && n.Name == part);
                if (folder is null) level.Add(folder = new(part, null));
                level = folder.Children;
            }
            var node = new SiteNode(site.Name, site);
            level.Add(node);
            if (site.Id == select) { node.IsSelected = true; Show(site, true); }
        }
        Raise(nameof(HasSites));
    }

    private static IEnumerable<SiteNode> All(IEnumerable<SiteNode> nodes) => nodes.SelectMany(n => All(n.Children).Prepend(n));
}
