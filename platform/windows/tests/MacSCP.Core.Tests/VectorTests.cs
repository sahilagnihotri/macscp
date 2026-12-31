using System.Text.Json;
using System.Text.Json.Serialization;
using MacSCP.Core.Files;
using MacSCP.Core.Sites;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Tests;

/// <summary>The cases in shared/test-vectors. The Mac version reads the same files, so the two cannot drift apart.</summary>
public class VectorTests
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static T Load<T>(string file)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Path.Combine(d.FullName, "shared", "test-vectors", file) is var path && File.Exists(path))
                return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json)!;
        throw new InvalidOperationException($"shared/test-vectors/{file} was not found");
    }

    private static void Same(object? expected, object? actual, string about) => Assert.True(Equals(expected, actual), $"{about}: expected {expected ?? "nothing"}, got {actual ?? "nothing"}");

    private sealed record NameCase(string Name, int Number, string Expected);

    [Fact]
    public void Conflict_names()
    {
        var cases = Load<NameCase[]>("conflict-names.json");
        Assert.NotEmpty(cases);
        Assert.All(cases, c => Assert.Equal(c.Expected, ConflictNaming.Candidate(c.Name, c.Number)));
    }

    private sealed record JoinCase(string Base, string Name, string Expected);
    private sealed record PartCase(string Path, string Expected);
    private sealed record SafeCase(string Name, bool Expected);
    private sealed record DeletableCase(string Path, string Home, bool Expected);
    private sealed record PathCases(JoinCase[] Join, PartCase[] Parent, PartCase[] LastComponent, SafeCase[] SafeName, DeletableCase[] Deletable);

    [Fact]
    public void Posix_paths()
    {
        var all = Load<PathCases>("posix-paths.json");
        Assert.All(new Array[] { all.Join, all.Parent, all.LastComponent, all.SafeName, all.Deletable }, Assert.NotEmpty);
        Assert.All(all.Join, c => Assert.Equal(c.Expected, PosixPath.Join(c.Base, c.Name)));
        Assert.All(all.Parent, c => Assert.Equal(c.Expected, PosixPath.Parent(c.Path)));
        Assert.All(all.LastComponent, c => Assert.Equal(c.Expected, PosixPath.LastComponent(c.Path)));
        Assert.All(all.SafeName, c => Same(c.Expected, PosixPath.IsSafeName(c.Name), c.ToString()));
        Assert.All(all.Deletable, c => Same(c.Expected, PosixPath.IsDeletable(c.Path, c.Home), c.ToString()));
    }

    private sealed record SiteFields(string? SecretAccount = null, string? Name = null, string? Folder = null, string? Host = null, int? Port = null, string? Username = null,
                                     SiteAuth? Auth = null, string? KeyPath = null, string? RemoteDirectory = null, string? LocalDirectory = null, string? Notes = null);
    private sealed record ConfigCase(string About, string[] Lines, SiteFields[] Sites, int Warnings);

    [Fact]
    public void Ssh_config()
    {
        var cases = Load<ConfigCase[]>("ssh-config.json");
        Assert.NotEmpty(cases);
        Assert.All(cases, c =>
        {
            var (sites, warnings) = SshConfigImporter.Parse(string.Join('\n', c.Lines), "me");
            Assert.Equal(c.Sites, sites.Select(s => new SiteFields(Name: s.Name, Host: s.Host, Port: s.Port, Username: s.Username, Auth: s.Auth, KeyPath: s.KeyPath)));
            Assert.All(sites, s => Assert.Equal("Imported from ssh_config", s.Folder));
            Same(c.Warnings, warnings.Count, $"{c.About}, warnings");
        });
    }

    private sealed class NoSecrets : ISecretStore
    {
        public string? Get(string account) => null;
        public void Set(string account, string value) => throw new InvalidOperationException();
        public void Remove(string account) => throw new InvalidOperationException();
    }

    private sealed record FileCase(string About, string Result, string[] Lines, SiteFields[]? Sites = null);

    [Fact]
    public void Sites_file()
    {
        var cases = Load<FileCase[]>("sites-file.json");
        Assert.NotEmpty(cases);
        Assert.All(cases, c =>
        {
            var folder = Directory.CreateTempSubdirectory("macscp-vectors-").FullName;
            try
            {
                var path = Path.Combine(folder, "sites.json");
                File.WriteAllText(path, string.Join('\n', c.Lines));
                var store = new SiteStore(path, new NoSecrets());
                var found = store.All().Select(s => new SiteFields(s.SecretAccount, s.Name, s.Folder, s.Host, s.Port, s.Username, s.Auth, s.KeyPath, s.RemoteDirectory, s.LocalDirectory, s.Notes));
                Assert.Equal(c.Sites ?? [], found);
                Same(c.Result == "damaged", store.RecoveredFrom is not null, $"{c.About}, moved aside");
                // Only a file from a newer version refuses changes. Any other says that there is no such site.
                var refusal = Assert.Throws<MacScpException>(() => store.Remove(Guid.NewGuid()));
                Same(c.Result == "newer", refusal.Message.Contains("newer version"), $"{c.About}, refused");
            }
            finally { Directory.Delete(folder, true); }
        });
    }

    private sealed record RuleCase(SiteFields Change, string? Problem);

    [Fact]
    public void Site_rules()
    {
        var cases = Load<RuleCase[]>("site-rules.json");
        Assert.NotEmpty(cases);
        Assert.All(cases, c =>
        {
            var s = c.Change;
            var site = new Site { Name = s.Name ?? "n", Folder = s.Folder ?? "", Host = s.Host ?? "h", Port = s.Port ?? 22, Username = s.Username ?? "u", Auth = s.Auth ?? SiteAuth.Agent, KeyPath = s.KeyPath };
            Assert.Equal(c.Problem, site.Problem());
        });
    }

    private sealed record SpeedCase(string About, double Window, double[][] Samples, double Now, double Speed, long Left, double? Seconds);

    [Fact]
    public void Speed_meter()
    {
        var cases = Load<SpeedCase[]>("speed-meter.json");
        Assert.NotEmpty(cases);
        Assert.All(cases, c =>
        {
            var meter = new SpeedMeter(c.Window);
            foreach (var s in c.Samples) meter.Record((long)s[1], s[0]);
            Same(c.Speed, meter.BytesPerSecond(c.Now), c.About);
            Same(c.Seconds, meter.Remaining(c.Left, c.Now)?.TotalSeconds, c.About);
        });
    }

    [Fact]
    public void Transfer_states()
    {
        var allowed = Load<Dictionary<TransferState, TransferState[]>>("transfer-states.json");
        var states = Enum.GetValues<TransferState>();
        Assert.Equal(states.Order(), allowed.Keys.Order());
        foreach (var from in states)
            foreach (var to in states) Same(allowed[from].Contains(to), from.CanMoveTo(to), $"{from} to {to}");
    }
}
