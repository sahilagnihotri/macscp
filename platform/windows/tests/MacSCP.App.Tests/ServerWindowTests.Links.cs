using System.Windows.Controls;
using MacSCP.App.Views;
using MacSCP.Core.Tests;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

public sealed partial class ServerWindowTests
{
    [Fact]
    public Task The_question_says_when_a_link_would_be_replaced() => WindowTests.WithAsync(New("links"), async (w, _, _) =>
    {
        const string says = "\"server.conf\" is a link. Replacing it removes the link and puts a file there. What the link points at stays as it is.";
        var files = New("links-files");
        File.WriteAllText(Path.Combine(files, "server.conf"), "new"); File.WriteAllText(Path.Combine(files, "plain.conf"), "new");
        TestServer.Shell($"cd {server.Remote} && printf old > goal.conf && ln -s goal.conf server.conf && printf old > plain.conf");
        await ConnectAsync(w, files);
        var m = w.Current.Model;
        await m.Local.RefreshAsync();
        async Task<string> AskedAsync(string name)
        {
            Assert.True(m.Transfer(m.Local, [m.Local.Rows.Single(r => r.Name == name)]));
            var ask = await DialogAsync($"\"{name}\" is already there");
            var text = string.Join('\n', WindowTests.All<TextBlock>(ask).Select(t => t.Text).Append((string)WindowTests.All<CheckBox>(ask).Single().Content));
            Press(ask, "AnswerReplace");
            await Ui.UntilAsync(() => m.Transfers.Rows.Any(r => r.Name == name && r.Job.State == TransferState.Done), name);
            return text;
        }
        var about = await AskedAsync("server.conf");
        Assert.Contains(says, about);
        Assert.Contains("the other links of this transfer", about);
        Assert.DoesNotContain("link", await AskedAsync("plain.conf"));
        Assert.Equal("new old regular file", TestServer.Shell($"cd {server.Remote} && echo $(cat server.conf) $(cat goal.conf) $(stat -c %F server.conf)"));
    });

    [Fact]
    public Task The_question_about_a_folder_on_a_link_says_folder() => WindowTests.WithAsync(New("link-folder"), async (w, _, _) =>
    {
        var files = New("link-folder-files");
        Directory.CreateDirectory(Path.Combine(files, "site")); File.WriteAllText(Path.Combine(files, "site", "f"), "new");
        TestServer.Shell($"cd {server.Remote} && mkdir goal-folder && ln -s goal-folder site");
        await ConnectAsync(w, files);
        var m = w.Current.Model;
        await m.Local.RefreshAsync();
        Assert.True(m.Transfer(m.Local, [m.Local.Rows.Single(r => r.Name == "site")]));
        var ask = await DialogAsync("\"site\" is already there");
        var text = string.Join('\n', WindowTests.All<TextBlock>(ask).Select(t => t.Text));
        Press(ask, "AnswerReplace");
        await Ui.UntilAsync(() => m.Transfers.Rows.Any(r => r.Name == "f" && r.Job.State == TransferState.Done), "f");
        Assert.Contains("Replacing it removes the link and puts a folder there.", text);
        Assert.Contains("Folder, ", text);
        Assert.Equal("directory new 0", TestServer.Shell($"cd {server.Remote} && echo $(stat -c %F site) $(cat site/f) $(ls goal-folder | wc -l)"));
    });
}
