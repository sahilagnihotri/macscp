using System.Windows.Controls;
using MacSCP.App.Models;
using MacSCP.Core.Editing;
using MacSCP.Core.Files;
using MacSCP.Core.Tests;

namespace MacSCP.App.Tests;

public sealed partial class ServerWindowTests
{
    [Fact]
    public Task The_window_asks_about_left_copies_after_the_login_to_their_server() => WindowTests.WithAsync(New("left"), async (w, _, _) =>
    {
        var folder = new EditFolder(w.Current.Model.Profile.EditRoot);
        var left = folder.Open(server.Remote + "/left.conf", new("left.conf", FileKind.File, 3, default), new(TestServer.Host, TestServer.Port, TestServer.User));
        File.WriteAllText(left.LocalPath, "one"); left.Arrived(); File.WriteAllText(left.LocalPath, "changed");
        Assert.False(folder.Close(left));
        var connecting = w.Dispatcher.InvokeAsync(() => w.Current.ConnectAsync((Site(New("left-files")), TestServer.Password, false))).Task.Unwrap();
        Click(await DialogAsync("SHA256:"), "AnswerTrustonce");
        bool Asks() => System.Windows.Application.Current.Windows.OfType<System.Windows.Window>().Any(x => x.IsLoaded && WindowTests.All<TextBlock>(x).Any(t => t.Text == "left.conf"));
        await Ui.UntilAsync(() => connecting.IsCompleted || Asks(), "the login");
        Assert.False(connecting.IsCompleted, "Nobody asked");
        Press(await DialogAsync("Copies from an earlier session"), "AnswerKeep");
        Assert.True(await EndAsync(connecting));
        Assert.Equal("changed", File.ReadAllText(left.LocalPath));
    });
}
