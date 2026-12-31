using MacSCP.App.Models;
using MacSCP.Core.Sites;

namespace MacSCP.App.Tests;

public sealed class LoginTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("macscp-app-").FullName;
    private readonly FakeDialogs _dialogs = new();
    private readonly Memory _secrets = new();
    private readonly SiteStore _store;
    private readonly LoginModel _login;

    private sealed class Memory : ISecretStore
    {
        public Dictionary<string, string> All { get; } = [];
        public string? Get(string account) => All.GetValueOrDefault(account);
        public void Set(string account, string value) => All[account] = value;
        public void Remove(string account) => All.Remove(account);
    }

    public LoginTests() { _store = new(Path.Combine(_root, "sites.json"), _secrets); _login = new(_store, _dialogs); }
    public void Dispose() => Directory.Delete(_root, true);

    private void Fill(string host = "h.example", string user = "u") => (_login.Host, _login.Username) = (host, user);

    [Fact]
    public void Takes_apart_what_people_paste()
    {
        Fill(" bob@h.example:2200 ", "");
        var s = _login.Read()!;
        Assert.Equal(("h.example", 2200, "bob", "bob@h.example"), (s.Host, s.Port, s.Username, s.Name));
        Fill("carol@other", "dave");
        Assert.Equal("dave", _login.Read()!.Username);
        Fill("fe80::1", "u");   // Not a port.
        Assert.Equal("fe80::1", _login.Read()!.Host);
    }

    [Theory]
    [InlineData("[::1]:2222", "::1", 2222)]
    [InlineData("bob@[fe80::1%4]:2200", "fe80::1%4", 2200)]
    [InlineData("[::1]", "::1", 22)]
    public void An_address_in_brackets_can_have_a_port(string typed, string host, int port)
    {
        Fill(typed);
        Assert.Equal((host, port), _login.Read() is { } s ? (s.Host, s.Port) : default);
    }

    [Theory]
    [InlineData("[::1")]
    [InlineData("[]:22")]
    [InlineData("[::1]x")]
    [InlineData("[::1]:x")]
    public void Brackets_that_do_not_fit_are_refused(string typed)
    {
        Fill(typed);
        Assert.Null(_login.Read());
    }

    [Theory]
    [InlineData("", "u", "22")]
    [InlineData("h", "", "22")]
    [InlineData("h", "u", "0")]
    [InlineData("h", "u", "x")]
    [InlineData("h", "u", "70000")]
    public void Says_what_is_missing(string host, string user, string port)
    {
        Fill(host, user); _login.Port = port;
        Assert.Null(_login.Login());
        Assert.NotNull(_login.Problem);
        Assert.False(_login.Save());
        Assert.Empty(_store.All());
    }

    [Fact]
    public void Saves_changes_and_deletes()
    {
        Fill(); (_login.Name, _login.Folder, _login.Secret) = ("One", "work/eu", "s1");
        Assert.True(_login.Save());
        Assert.True(_login.IsSaved);
        Assert.Equal("", _login.Secret);   // Not kept on screen.
        Assert.Contains("Saved", _login.SecretHint);
        Assert.Equal("eu", _login.Tree.Single().Children.Single().Name);
        _login.Name = "Two";
        Assert.True(_login.Save());
        var site = Assert.Single(_store.All());
        Assert.Equal(("Two", "s1"), (site.Name, _store.Secret(site)));   // An empty field does not wipe the password.
        _dialogs.OnConfirm = _ => false;
        _login.Delete();
        Assert.Single(_store.All());
        _dialogs.OnConfirm = _ => true;
        _login.Delete();
        Assert.Empty(_store.All());
        Assert.Empty(_secrets.All);
        Assert.False(_login.IsSaved);
        Assert.Equal("", _login.Host);
        Assert.False(_login.HasSites);
    }

    [Fact]
    public void A_saved_password_never_goes_to_another_server()
    {
        Fill(); _login.Secret = "s1";
        _login.Save();
        Assert.True(_login.Login()!.Value.IsSaved);
        foreach (var change in new Action[] { () => _login.Host = "evil.example", () => _login.Port = "23", () => _login.Username = "x", () => _login.Auth = SiteAuth.KeyFile })
        {
            _login.Choose(_login.Tree[0]);
            change(); _login.KeyPath = @"C:\key";
            var login = _login.Login()!.Value;
            Assert.False(login.IsSaved);
            Assert.Null(login.Secret);
        }
        _login.Choose(_login.Tree[0]);
        _login.Host = "evil.example";
        _login.Save();
        Assert.Empty(_secrets.All);   // Saving the change does not carry the password over either.
        _login.Secret = "typed";
        Assert.Equal("typed", _login.Login()!.Value.Secret);
    }

    [Fact]
    public void The_fields_follow_the_kind_of_login()
    {
        Assert.Equal((false, true, "Password"), (_login.UsesKey, _login.UsesSecret, _login.SecretLabel));
        _login.Auth = SiteAuth.KeyFile;
        Assert.Equal((true, true, "Passphrase"), (_login.UsesKey, _login.UsesSecret, _login.SecretLabel));
        _login.Auth = SiteAuth.Agent;
        Assert.Equal((false, false), (_login.UsesKey, _login.UsesSecret));
    }

    [Fact]
    public void Imports_an_ssh_config_once()
    {
        var file = Path.Combine(_root, "config");
        File.WriteAllText(file, "Host web\n  HostName web.example\n  User ann\n  Port 2022\n");
        _login.Import(file);
        Assert.StartsWith("Imported 1 site.", _login.Notice);
        Assert.Equal("web.example", Assert.Single(_store.All()).Host);
        _login.Import(file);
        Assert.Contains("1 were here already", _login.Notice);
        Assert.Single(_store.All());
        _login.Import(Path.Combine(_root, "none"));
        Assert.StartsWith("There is no ssh config", _login.Notice);
    }

    [Fact]
    public void A_damaged_list_is_kept_and_explained()
    {
        File.WriteAllText(Path.Combine(_root, "sites.json"), "{ broken");
        var login = new LoginModel(new(Path.Combine(_root, "sites.json"), _secrets), _dialogs);
        Assert.Contains("could not be read", login.Notice);
        Assert.False(login.HasSites);
    }
}
