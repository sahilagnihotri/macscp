using MacSCP.App.Models;
using MacSCP.Core.Tests;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

/// <summary>Links that are picked in a pane or dropped from Explorer.</summary>
public sealed class PickedLinkTests(TestServer server) : MainTestBase(server), IClassFixture<TestServer>
{
    private static TransferJob Job(MainModel m, string name) => m.Transfers.Queue!.Snapshot().Single(j => j.Name == name);
    private static Task Listed(MainModel m, int jobs) => Ui.UntilAsync(() => m.Transfers.Queue!.Snapshot() is var all && all.Count >= jobs && all.All(j => !j.State.IsActive()), $"{jobs} transfers to end");

    [Fact]
    public Task Picked_links_bring_what_they_lead_to_and_a_bad_one_stops_nobody() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path} && mkdir real && printf one > real/one && ln -s real folder && ln -s real/one file && ln -s /nowhere bad && printf plain > plain");
        await m.Remote.RefreshAsync();
        Assert.True(m.Transfer(m.Remote, [.. m.Remote.Rows.Where(r => r.Name is "folder" or "file" or "bad" or "plain")]));
        await Listed(m, 5);
        string At(string n) => File.ReadAllText(Path.Combine(m.Local.Path, n));
        Assert.Equal("one one plain", $"{At(@"folder\one")} {At("file")} {At("plain")}");
        Assert.Equal(TransferState.Skipped, Job(m, "bad").State);
        Assert.Contains("leads nowhere", Job(m, "bad").Reason);
        Assert.False(Path.Exists(Path.Combine(m.Local.Path, "bad")));
    });

    [Fact]
    public Task A_picked_link_is_never_moved() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"cd {m.Remote.Path} && printf x > goal && ln -s goal link && printf y > plain");
        await m.Remote.RefreshAsync();
        _dialogs.OnConfirm = _ => true;
        Assert.True(m.Transfer(m.Remote, [Row(m.Remote, "link"), Row(m.Remote, "plain")], move: true));
        await Listed(m, 2);
        Assert.Contains("not moved", Job(m, "link").Reason);
        Assert.Equal("goal link", TestServer.Shell($"ls {m.Remote.Path} | xargs"));
        Assert.Equal(["plain"], Directory.EnumerateFileSystemEntries(m.Local.Path).Select(Path.GetFileName));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_junction_of_this_PC_sends_its_folder(bool dropped) => WithAsync(async (m, _) =>
    {
        var root = m.Local.Path;
        Directory.CreateDirectory(Path.Combine(root, "real")); File.WriteAllText(Path.Combine(root, "real", "f"), "x");
        Junction.Create(Path.Combine(root, "link"), Path.Combine(root, "real"));
        await m.Local.RefreshAsync();
        Assert.True(dropped ? m.Upload([Path.Combine(root, "link")]) : m.Transfer(m.Local, [Row(m.Local, "link")]));
        await Listed(m, 2);
        Assert.Equal("link link/f", TestServer.Shell($"cd {m.Remote.Path} && find . -mindepth 1 | sed 's|^./||' | sort | xargs"));
    });

    [Fact]
    public Task A_link_in_a_folder_that_was_swapped_since_it_was_listed_is_not_followed() => WithAsync(async (m, _) =>
    {
        var root = m.Local.Path;
        foreach (var d in new[] { "open", "private" })
        {
            Directory.CreateDirectory(Path.Combine(root, d, "goal")); File.WriteAllText(Path.Combine(root, d, "goal", "f"), d);
            Junction.Create(Path.Combine(root, d, "link"), Path.Combine(root, d, "goal"));
        }
        await m.Local.GoAsync(Path.Combine(root, "open"));
        var row = Row(m.Local, "link");
        Directory.Move(Path.Combine(root, "open"), Path.Combine(root, "old")); Junction.Create(Path.Combine(root, "open"), Path.Combine(root, "private"));
        Assert.True(m.Transfer(m.Local, [row]));
        await Listed(m, 1);
        Assert.Contains("replaced meanwhile", Assert.Single(m.Transfers.Queue!.Snapshot()).Reason);
        Assert.Equal("", TestServer.Shell($"ls -A {m.Remote.Path}"));
    });
}
