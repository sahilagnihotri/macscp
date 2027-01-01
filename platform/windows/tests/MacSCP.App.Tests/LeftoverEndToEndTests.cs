using System.Windows.Automation;
using MacSCP.Core.Tests;

namespace MacSCP.App.Tests;

/// <summary>The real program is ended by force while files of the server are open, and started again.</summary>
public sealed class LeftoverEndToEndTests(TestServer server) : IClassFixture<TestServer>
{
    // The app must be able to replace the record while it is read here.
    private static string Text(string file)
    {
        try { using var s = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)); return s.ReadToEnd(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    private async Task LogInAsync(Driver app, string files)
    {
        foreach (var (id, text) in new[] { ("Host", TestServer.Host), ("Port", TestServer.Port.ToString()), ("Username", TestServer.User), ("Secret", TestServer.Password), ("RemoteDirectory", server.Remote), ("LocalDirectory", files) })
            await app.PutAsync(id, text);
        await app.ClickAsync("Login");
    }

    [Fact]
    public async Task The_next_start_asks_once_about_a_changed_copy()
    {
        var files = Directory.CreateDirectory(Path.Combine(server.Local, "files")).FullName;
        var profile = Directory.CreateDirectory(Path.Combine(server.Local, "profile")).FullName;
        var edit = Directory.CreateDirectory(Path.Combine(profile, "edit")).FullName;
        TestServer.Shell($"printf one > {server.Remote}/changed.txt; printf one > {server.Remote}/same.txt");
        // An editor that ends at once.
        File.WriteAllText(Path.Combine(profile, "state.json"), System.Text.Json.JsonSerializer.Serialize(new { Editor = Path.Combine(Environment.SystemDirectory, "sort.exe") }));
        using (var app = new Driver(profile))
        {
            await LogInAsync(app, files);
            await app.ClickAsync("AnswerTrustonce");
            int n = 0;
            foreach (var name in new[] { "changed.txt", "same.txt" })
            {
                await app.SelectAsync("RemoteList", name);
                await app.ClickAsync("KeyEdit");
                n++;
                await app.UntilAsync(() => Task.FromResult(Directory.GetFiles(edit, "*.json").Count(f => Text(f).Contains("\"Arrived\":true")) == n), name + " in the editor");
            }
            await app.EndByForceAsync();
        }
        foreach (var record in Directory.GetFiles(edit, "*.json")) Assert.DoesNotContain(TestServer.Password, File.ReadAllText(record));
        string Copy(string name) => Directory.GetFiles(edit, name, SearchOption.AllDirectories).Single();
        var copy = Copy("changed.txt");
        Assert.Equal("one", File.ReadAllText(Copy("same.txt")));
        File.WriteAllText(copy, "changed after the end");

        using (var app = new Driver(profile))
        {
            var list = await app.FindAsync("Leftovers");
            app.Picture("copies from before");
            var row = Assert.Single(list.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)).Cast<AutomationElement>());
            Assert.StartsWith($"changed.txt. {server.Remote}/changed.txt on {TestServer.User}@{TestServer.Host}:{TestServer.Port}. Last saved ", row.Current.Name);
            Assert.Equal(copy, Directory.GetFiles(edit, "*.txt", SearchOption.AllDirectories).Single());
            await app.ClickAsync("AnswerKeep");
            await app.FindAsync("Host");
            await app.EndByForceAsync();
        }
        using (var app = new Driver(profile))
        {
            await app.FindAsync("Host");   // The login comes after the question, so there was none.
            Assert.Equal(0, app.Count("Leftovers"));
            Assert.Equal("changed after the end", File.ReadAllText(copy));
            Assert.Equal("one", TestServer.Shell($"cat {server.Remote}/changed.txt"));   // Never sent by itself.
            await LogInAsync(app, files);
            await app.ClickAsync("AnswerTrustonce");
            await app.FindAsync("Leftovers");
            app.Picture("copies after the login");
            await app.ClickAsync("AnswerSend");
            await app.UntilAsync(() => Task.FromResult(TestServer.Shell($"cat {server.Remote}/changed.txt 2>/dev/null || true") == "changed after the end"), "the copy on the server");
            await app.UntilAsync(() => Task.FromResult(!File.Exists(copy)), "the copy to go");
            Assert.Equal(0, await app.QuitAsync());
        }
    }
}

internal sealed partial class Driver
{
    /// <summary>As Task Manager does it. Only the program this driver started.</summary>
    public async Task EndByForceAsync()
    {
        _process.Kill();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(Ui.Patience));
        await _process.WaitForExitAsync(limit.Token);
    }
}
