using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace MacSCP.Core.Sites;

/// <summary>
/// The saved sites in one JSON file.
/// The file never holds a secret. Writes go to a temporary file that then replaces the old one. A damaged file is
/// moved aside, never overwritten. A file from a newer version of the app is left alone and changes are refused.
/// </summary>
public sealed class SiteStore(string path, ISecretStore secrets)
{
    public const int FormatVersion = 1;

    private sealed class GuidUpper : JsonConverter<Guid>   // The form Swift writes.
    {
        public override Guid Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => Guid.ParseExact(r.GetString() ?? "", "D");
        public override void Write(Utf8JsonWriter w, Guid v, JsonSerializerOptions o) => w.WriteStringValue(v.ToString("D").ToUpperInvariant());
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        Converters = { new GuidUpper(), new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    // Two windows, or two copies of the app, share the file. So each change reads it again and writes it before anybody else may.
    private readonly string _mutex = @"Local\MacSCP-sites-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));
    private long? _newer;

    private sealed class Turn : IDisposable
    {
        private readonly Mutex _mutex;
        public Turn(string name)
        {
            // One of the two copies may run as administrator. Then the other cannot open the mutex while it is in use, which is never long.
            for (var end = DateTime.UtcNow.AddSeconds(10); ; Thread.Sleep(20))
                try { _mutex = new(false, name); break; }
                catch (UnauthorizedAccessException) when (DateTime.UtcNow < end) { }
                catch (UnauthorizedAccessException) { throw Busy(); }
            bool mine;
            try { mine = _mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { mine = true; }   // The other one ended in the middle. The file is replaced in one step, so it is whole.
            if (mine) return;
            _mutex.Dispose();
            throw Busy();
        }
        private static MacScpException Busy() => MacScpException.Local("Another MacSCP window is using the saved sites. Try again.");
        public void Dispose() { _mutex.ReleaseMutex(); _mutex.Dispose(); }
    }

    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MacSCP", "sites.json");

    /// <summary>Where a damaged file was moved to, if that happened.</summary>
    public string? RecoveredFrom { get; private set; }

    public IReadOnlyList<Site> All()
    {
        using (new Turn(_mutex))
            return [.. Load().OrderBy(s => s.Folder, StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    public string? Secret(Site site) => secrets.Get(site.SecretAccount);

    public void Add(Site site, string? secret = null)
    {
        using (new Turn(_mutex))
        {
            var sites = Writable();
            Check(site, sites);
            if (sites.Exists(s => s.Id == site.Id)) throw MacScpException.Local("A site with this id already exists.");
            Save([.. sites, site]);
            try { StoreSecret(site, secret); }
            catch { Save(sites); throw; }
        }
    }

    /// <param name="secret">Null keeps what is saved, "" deletes it, anything else replaces it.</param>
    public void Update(Site site, string? secret = null)
    {
        using (new Turn(_mutex))
        {
            var sites = Writable();
            int i = sites.FindIndex(s => s.Id == site.Id);
            if (i < 0) throw MacScpException.Local("The site no longer exists.");
            Check(site, sites);
            // What was saved for one server, user or key must not be sent to another, and a password is not a passphrase.
            // So it goes first. If that fails nothing has changed, and if a later step fails there is no secret left to misuse.
            if (!sites[i].IsSameLogin(site)) secrets.Remove(site.SecretAccount);
            Save(new List<Site>(sites) { [i] = site });
            try { StoreSecret(site, site.Auth == SiteAuth.Agent ? "" : secret); }
            catch { Save(sites); throw; }
        }
    }

    public void Remove(Guid id)
    {
        using (new Turn(_mutex))
        {
            var sites = Writable();
            var gone = sites.Find(s => s.Id == id) ?? throw MacScpException.Local("The site no longer exists.");
            Save([.. sites.Where(s => s.Id != id)]);
            secrets.Remove(gone.SecretAccount);
        }
    }

    /// <summary>Adds many. Names that exist in the folder are skipped, so importing twice duplicates nothing.</summary>
    public (int Added, int Skipped) AddImported(IEnumerable<Site> imported)
    {
        using (new Turn(_mutex))
        {
            var before = Writable();
            var sites = new List<Site>(before);
            int skipped = 0;
            foreach (var s in imported)
            {
                if (s.Problem() is not null || Taken(s, sites)) skipped++; else sites.Add(s);
            }
            if (sites.Count > before.Count) Save(sites);
            return (sites.Count - before.Count, skipped);
        }
    }

    private static bool Taken(Site site, List<Site> sites) => sites.Exists(s => s.Id != site.Id && s.Folder == site.Folder && s.Name == site.Name);

    private static void Check(Site site, List<Site> sites)
    {
        if (site.Problem() is { } problem) throw MacScpException.Local(problem);
        if (Taken(site, sites)) throw MacScpException.Local($"There is already a site called \"{site.Name}\" in this folder.");
    }

    private void StoreSecret(Site site, string? secret)
    {
        if (secret is null) return;
        if (secret.Length == 0) secrets.Remove(site.SecretAccount); else secrets.Set(site.SecretAccount, secret);
    }

    private List<Site> Writable()
    {
        var sites = Load();
        return _newer is null ? sites
            : throw MacScpException.Local($"{path} was written by a newer version of MacSCP (format {_newer}). It is left as it is, so sites cannot be changed here.");
    }

    private List<Site> Load()
    {
        _newer = null;
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw MacScpException.Local($"Cannot read {path}: {e.Message}", e); }
        try
        {
            var root = JsonNode.Parse(text) as JsonObject ?? throw new JsonException("not an object");
            // The version first: a newer file is recognised even if its sites mean nothing to us.
            long version = root["version"] is JsonValue v && v.TryGetValue(out long n) ? n : throw new JsonException("no version");
            if (version > FormatVersion) { _newer = version; return []; }
            var sites = root["sites"].Deserialize<List<Site>>(Json) ?? throw new JsonException("no sites");
            return sites.Contains(null!) ? throw new JsonException("an empty site") : sites;
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or ArgumentException)   // The last one: a key given twice.
        {
            var aside = Path.Combine(Path.GetDirectoryName(path)!, $"sites.corrupt-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.json");
            try { File.Move(path, aside, overwrite: false); }
            catch (Exception m) when (m is IOException or UnauthorizedAccessException) { throw MacScpException.Local($"{path} is damaged and could not be moved aside: {m.Message}", m); }
            RecoveredFrom = aside;
            return [];
        }
    }

    private void Save(List<Site> sites)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var temporary = Path.Combine(folder, $".sites-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(folder);
            var root = new JsonObject { ["sites"] = JsonSerializer.SerializeToNode(sites, Json), ["version"] = FormatVersion };
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(file, root, Json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            throw MacScpException.Local($"Cannot save the sites: {e.Message}", e);
        }
    }
}
