using System.Text.Json.Nodes;
using MacSCP.Core.Sftp;
using MacSCP.Core.Sites;

namespace MacSCP.Core.Tests;

public sealed class SiteTests : IDisposable
{
    private sealed class MemoryStore : ISecretStore
    {
        public Dictionary<string, string> Items { get; } = [];
        public bool Fail { get; set; }
        public string? Get(string a) => Items.GetValueOrDefault(a);
        public bool FailRemove { get; set; }
        public void Set(string a, string v) { if (Fail) throw MacScpException.Local("store is broken"); Items[a] = v; }
        public void Remove(string a) { if (FailRemove) throw MacScpException.Local("store is broken"); Items.Remove(a); }
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("macscp-sites-").FullName;
    private readonly MemoryStore _secrets = new();
    private string FilePath => Path.Combine(_dir, "sub", "sites.json");
    private SiteStore Store() => new(FilePath, _secrets);
    private static Site New(string name = "web", SiteAuth auth = SiteAuth.Password) => new() { Name = name, Host = "example.org", Username = "me", Auth = auth };
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Saved_sites_come_back_and_the_file_never_holds_the_secret()
    {
        var site = New() with { Folder = "Work/A", Port = 2200, Auth = SiteAuth.KeyFile, KeyPath = "~/.ssh/id", RemoteDirectory = "/srv", LocalDirectory = @"D:\x", Notes = "å" };
        Store().Add(site, "hunter2");
        Assert.Equal(site, Assert.Single(Store().All()));
        Assert.Equal("hunter2", Store().Secret(site));
        Assert.DoesNotContain("hunter2", File.ReadAllText(FilePath));
        Assert.Equal(["sites.json"], Directory.GetFiles(Path.GetDirectoryName(FilePath)!).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Two_copies_of_the_app_lose_nothing()
    {
        SiteStore a = Store(), b = Store();
        a.All(); b.All();
        await Task.WhenAll(new[] { a, b, Store(), Store() }.Select((s, n) => Task.Run(() => { for (int i = 0; i < 15; i++) s.Add(New($"{n}-{i}")); })));
        Assert.Equal(60, a.All().Count);
        var one = b.All()[0];
        a.Remove(one.Id);
        Assert.DoesNotContain(one, b.All());
        Assert.Throws<MacScpException>(() => b.Update(one));
    }

    // Written out by hand in the layout Swift's JSONEncoder uses (pretty printed, sorted keys, nil left out).
    [Fact]
    public void Reads_the_mac_file_and_writes_the_same_fields()
    {
        const string mac = """
        {
          "sites" : [
            {
              "auth" : "keyFile",
              "folder" : "",
              "host" : "h",
              "id" : "3F2504E0-4F89-41D3-9A0C-0305E82C3301",
              "keyPath" : "~\/.ssh\/id",
              "localDirectory" : "",
              "name" : "n",
              "notes" : "",
              "port" : 22,
              "remoteDirectory" : "",
              "username" : "u"
            }
          ],
          "version" : 1
        }
        """;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, mac);
        var store = Store();
        var site = Assert.Single(store.All());
        Assert.Equal(("n", SiteAuth.KeyFile, "~/.ssh/id"), (site.Name, site.Auth, site.KeyPath));
        store.Update(site);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(mac), JsonNode.Parse(File.ReadAllText(FilePath))), File.ReadAllText(FilePath));
        store.Update(site with { Auth = SiteAuth.Agent, KeyPath = null });
        Assert.DoesNotContain("keyPath", File.ReadAllText(FilePath));
    }

    [Fact]
    public void Secrets_follow_the_site()
    {
        var store = Store(); var site = New();
        store.Add(site, "one");
        store.Update(site with { Name = "renamed" }); Assert.Equal("one", store.Secret(site));
        store.Update(site, "two"); Assert.Equal("two", store.Secret(site));
        store.Update(site with { Auth = SiteAuth.KeyFile, KeyPath = "k" }); Assert.Null(store.Secret(site));
        foreach (var other in new[] { site with { Host = "other" }, site with { Port = 23 }, site with { Username = "other" } })
        {
            store.Update(site, "mine"); store.Update(other); Assert.Null(store.Secret(site));
            store.Update(site, "mine"); store.Update(other, "new"); Assert.Equal("new", store.Secret(site));
        }
        store.Update(site, "three"); store.Update(site, ""); Assert.Null(store.Secret(site));
        store.Update(site, "four"); store.Update(site with { Auth = SiteAuth.Agent }, "five"); Assert.Null(store.Secret(site));
        store.Update(site, "six"); store.Remove(site.Id); Assert.Empty(_secrets.Items);
        Assert.Empty(Store().All());
    }

    [Fact]
    public void A_secret_that_cannot_be_saved_leaves_no_half_added_site()
    {
        _secrets.Fail = true;
        Assert.Throws<MacScpException>(() => Store().Add(New(), "x"));
        Assert.Empty(Store().All());
    }

    [Fact]
    public void A_failing_store_never_leaves_a_secret_with_another_kind_of_login()
    {
        var site = New() with { Auth = SiteAuth.KeyFile, KeyPath = "k" };
        Store().Add(site, "passphrase");
        // The old secret cannot be removed: nothing changes.
        _secrets.FailRemove = true;
        Assert.Throws<MacScpException>(() => Store().Update(site with { Auth = SiteAuth.Password }, "password"));
        Assert.Equal(SiteAuth.KeyFile, Store().All()[0].Auth);
        Assert.Equal("passphrase", Store().Secret(site));
        // The new one cannot be saved: the site stays as it was, and the old secret is gone.
        (_secrets.FailRemove, _secrets.Fail) = (false, true);
        Assert.Throws<MacScpException>(() => Store().Update(site with { Auth = SiteAuth.Password }, "password"));
        Assert.Equal(SiteAuth.KeyFile, Store().All()[0].Auth);
        Assert.Null(Store().Secret(site));
    }

    [Fact]
    public void Names_are_unique_per_folder()
    {
        var store = Store(); store.Add(New("a")); store.Add(New("a") with { Folder = "F" });
        Assert.Throws<MacScpException>(() => store.Add(New("a")));
        var b = New("b"); store.Add(b);
        Assert.Throws<MacScpException>(() => store.Update(b with { Name = "a" }));
        Assert.Throws<MacScpException>(() => store.Add(b with { Name = "c" }));
        Assert.Throws<MacScpException>(() => store.Update(New("z")));
        Assert.Throws<MacScpException>(() => store.Remove(Guid.NewGuid()));
        Assert.Equal((1, 2), store.AddImported([New("a"), New("new"), New("bad") with { Host = "" }]));
        Assert.Equal(["a", "b", "new", "a"], Store().All().Select(s => s.Name));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"version\":1}")]
    [InlineData("{\"version\":1,\"sites\":[{\"name\":\"x\"}]}")]
    [InlineData("{\"version\":1,\"sites\":[{\"id\":\"zz\",\"name\":\"x\",\"host\":\"h\",\"username\":\"u\"}]}")]
    [InlineData("{\"version\":1,\"sites\":[{\"name\":null,\"host\":\"h\",\"username\":\"u\"}]}")]
    [InlineData("")]
    [InlineData("{\"version\":1,\"sites\":[null]}")]
    [InlineData("{\"version\":1,\"version\":1,\"sites\":[]}")]
    public void A_damaged_file_is_kept_aside(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);
        var store = Store();
        Assert.Empty(store.All());
        Assert.Equal(content, File.ReadAllText(store.RecoveredFrom!));
        store.Add(New());
        Assert.Single(Store().All());
    }

    [Theory]
    [InlineData("2")]
    [InlineData("99999999999")]
    public void A_newer_file_is_left_alone(string version)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string newer = "{\"version\":" + version + ",\"sites\":{\"new\":\"layout\"}}";
        File.WriteAllText(FilePath, newer);
        var store = Store();
        Assert.Empty(store.All());
        Assert.Throws<MacScpException>(() => store.Add(New()));
        Assert.Throws<MacScpException>(() => store.AddImported([New()]));
        Assert.Null(store.RecoveredFrom);
        Assert.Equal(newer, File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_failed_save_changes_nothing()
    {
        var store = Store(); store.Add(New("a"));
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<MacScpException>(() => store.Add(New("b")));
        Assert.Equal(["a"], store.All().Select(s => s.Name));
        Assert.Equal(["a"], Store().All().Select(s => s.Name));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(FilePath)!));
    }

    [Fact]
    public void Problems()
    {
        Assert.Null(New().Problem());
        Site[] bad = [New(" "), New("a\nb"), New() with { Host = " " }, New() with { Host = "-oProxy" }, New() with { Host = "a b" }, New() with { Host = "a/b" }, New() with { Host = "u@h" },
            New() with { Port = 0 }, New() with { Port = 65536 }, New() with { Username = "" }, New() with { Username = "a\0" }, New(auth: SiteAuth.KeyFile),
            New() with { Folder = "a//b" }, New() with { Folder = "../x" }, New() with { Folder = "/" }];
        Assert.All(bad, s => Assert.NotNull(s.Problem()));
    }

    [Fact]
    public void Connection_settings()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(new Authentication.Password("p"), New().ToConnection("p").Authentication);
        Assert.Throws<MacScpException>(() => New().ToConnection(null));
        Assert.Throws<MacScpException>(() => (New() with { Host = "" }).ToConnection("p"));
        var key = New(auth: SiteAuth.KeyFile) with { KeyPath = "~/.ssh/id", Host = " h " };
        Assert.Equal(new Authentication.KeyFile(home + @"\.ssh\id"), key.ToConnection("").Authentication);
        Assert.Equal("h", key.ToConnection(null).Host);
        Assert.IsType<Authentication.Agent>(New(auth: SiteAuth.Agent).ToConnection(null).Authentication);
    }

    [Fact]
    public void Credential_manager_round_trip_under_a_throwaway_prefix()
    {
        var store = new CredentialManagerStore("MacSCP-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Null(store.Get("a"));
            store.Set("a", "pässwörd 🔑"); Assert.Equal("pässwörd 🔑", store.Get("a"));
            store.Set("a", "second"); Assert.Equal("second", store.Get("a"));
            Assert.Throws<MacScpException>(() => store.Set("a", new string('x', 1281)));
            store.Set("a", new string('x', 1280)); Assert.Equal(1280, store.Get("a")!.Length);
        }
        finally { store.Remove("a"); }
        Assert.Null(store.Get("a"));
        store.Remove("a");
    }
}

public class SshConfigTests
{
    private static Dictionary<string, Site> Parse(string text) => SshConfigImporter.Parse(text, "me").Sites.ToDictionary(s => s.Name);

    [Fact]
    public void First_value_wins_and_patterns_give_defaults()
    {
        var s = Parse("""
            Port 2201
            Host web db "with space"
              HostName %h.example.org
              User=deploy
            Host !db *
              User late
              IdentityFile "~/.ssh/my key"   # comment
            Host db
              Port 9
              IdentityFile none
            Host *.lan ?
              User never
            """.Replace("\n", "\r\n"));
        Assert.Equal(["web", "db"], s.Keys);
        Assert.Equal(("web.example.org", 2201, "deploy", SiteAuth.KeyFile, "~/.ssh/my key"), (s["web"].Host, s["web"].Port, s["web"].Username, s["web"].Auth, s["web"].KeyPath));
        Assert.Equal((2201, "deploy", SiteAuth.Agent, null), (s["db"].Port, s["db"].Username, s["db"].Auth, s["db"].KeyPath));
        Assert.All(s.Values, x => Assert.Equal("Imported from ssh_config", x.Folder));
    }

    [Fact]
    public void Defaults_comments_and_odd_lines()
    {
        var s = Parse("# Host no\nHost plain\n\nHostName\nHost = eq\n\tPort = 23 # x\n");
        Assert.Equal(("plain", 22, "me", SiteAuth.Agent), (s["plain"].Host, s["plain"].Port, s["plain"].Username, s["plain"].Auth));
        Assert.Equal(23, s["eq"].Port);
        Assert.Empty(Parse(""));
    }

    [Fact]
    public void What_is_left_out_is_reported()
    {
        var (sites, warnings) = SshConfigImporter.Parse("Include other\nMatch host x\n User evil\nHost a\n Port zero\nHost b", "me");
        Assert.Equal(["b"], sites.Select(s => s.Name));
        Assert.Equal("me", sites[0].Username);
        Assert.Equal(3, warnings.Count);
    }

    // Not in the shared examples, because the Mac does not warn yet. DEFER(W-mac-parity)
    [Fact]
    public void A_way_through_another_server_is_not_used_and_that_is_said_once()
    {
        var (sites, warnings) = SshConfigImporter.Parse("Host plain\n ProxyJump none\nHost a b\n ProxyJump gate\nHost c\n ProxyCommand nc %h %p\nHost bad\n Port 0\n ProxyJump gate", "me");
        Assert.Equal(["plain", "a", "b", "c"], sites.Select(s => s.Name));
        Assert.Equal(2, warnings.Count);
        Assert.EndsWith("concerns a, b, c.", warnings[0]);
        Assert.EndsWith("s1, s2, s3, s4, s5 and 2 more.", SshConfigImporter.Parse("Host s1 s2 s3 s4 s5 s6 s7\nHost *\n ProxyJump gate", "me").Warnings.Single());
    }

    [Theory]
    [InlineData("*", "", true)] [InlineData("a*c", "abbc", true)] [InlineData("a*c", "abbd", false)] [InlineData("?", "", false)] [InlineData("?b", "ab", true)]
    [InlineData("*a*b", "xayab", true)] [InlineData("A", "a", false)] [InlineData("**", "x", true)] [InlineData("a", "ab", false)] [InlineData("*", "a*b", true)] [InlineData("a*b", "a*xb", true)]
    public void Glob_matching(string pattern, string text, bool match) => Assert.Equal(match, Glob.IsMatch(pattern, text));
}
