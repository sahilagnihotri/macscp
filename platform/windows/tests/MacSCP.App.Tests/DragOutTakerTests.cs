using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MacSCP.App.Models;
using MacSCP.App.Views;
using MacSCP.Core.Sftp;
using MacSCP.Core.Sites;
using MacSCP.Core.Tests;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

/// <summary>Whether another program still copies, when it crashes and when it waits for its user.</summary>
public sealed class DragOutTakerTests(TestServer server) : IClassFixture<TestServer>
{
    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(server.Local, name)).FullName;

    private Task WithCopyAsync(string name, Func<MainWindow, MainModel, Action, OfferedFiles, string, Task> test, Action<string>? prepare = null, bool fast = false) => WindowTests.WithAsync(Folder(name + "-profile"), async (w, _, _) =>
    {
        using var line = new SlowLink(TestServer.Port, 100_000_000);
        string there = $"{server.Remote}/{name}", to = Folder(name + "-to");
        TestServer.Shell($"mkdir {there} && truncate -s 50000000 {there}/a.bin");
        prepare?.Invoke(to);
        var m = w.Current.Model;
        await using (var first = new SftpSession(server.Settings(prompter: new Prompter(HostKeyDecision.TrustAndSave)) with { KnownHostsPath = m.Profile.KnownHosts, Port = line.Port })) await first.ConnectAsync();
        Assert.True(await m.ConnectAsync(new() { Name = "Test", Host = TestServer.Host, Port = line.Port, Username = TestServer.User, Auth = SiteAuth.Password, LocalDirectory = Folder(name + "-here"), RemoteDirectory = there }, TestServer.Password, false));
        await Ui.UntilAsync(() => m.Remote.Rows.Count > 1, "the folder of the server");
        ((ListView)w.Current.RemoteView.FindName("List")).SelectAll();
        if (!fast) line.BytesPerSecond = 200_000;
        var other = await OtherProgram.StartAsync(to);
        bool ended = false;
        try
        {
            OtherProgram.DropOn(w.Current.RemoteView.StartDrag);
            Assert.True(m.IsCopyingOut || fast);   // At once: the window can be closed before the first request.
            await test(w, m, () => { ended = true; other.Dispose(); }, m.Offered.Single(), to);
        }
        finally { if (!ended) other.Dispose(); }
    });

    [Fact]
    public Task A_program_that_crashed_no_longer_copies() => WithCopyAsync("crash", async (_, m, crash, offer, to) =>
    {
        await Ui.UntilAsync(() => File.Exists(Path.Combine(to, "a.bin")) && offer.IsConnected, "the copy to begin");
        crash();
        Assert.False(m.IsCopyingOut);   // At once, not after two minutes.
        Assert.False(MainModel.MustAsk([m]));
    });

    [Fact]
    public Task A_program_that_has_finished_and_runs_on_no_longer_copies() => WithCopyAsync("finished", async (_, m, _, offer, to) =>
    {
        await Ui.UntilAsync(() => offer.Taker?.Invoke() is null && new FileInfo(Path.Combine(to, "a.bin")) is { Exists: true, Length: 50_000_000 }, "the whole file", 30);
        Assert.False(m.IsCopyingOut);
    }, fast: true);

    [Fact]
    public Task A_program_that_waits_for_its_user_still_copies() => WithCopyAsync("waits", async (_, m, _, offer, to) =>
    {
        await Ui.UntilAsync(() => offer.Taker?.Invoke() is true && DragOutTests.OtherWindows().Count > 0, "the shell to ask whether to replace the file");   // From now on it wants nothing from us.
        Assert.True(offer.IsConnected);
        offer.Rest();             // As after two minutes without a request.
        await Task.Delay(300);
        Assert.False(offer.IsConnected);
        Assert.True(m.IsCopyingOut);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(to, "a.bin")));
        await m.DisconnectAsync();
        Assert.False(m.IsCopyingOut);
    }, to => File.WriteAllText(Path.Combine(to, "a.bin"), "mine"));

    [Fact]
    public Task Closing_the_window_during_the_copy_asks_and_a_yes_ends_it() => WithCopyAsync("closing", async (w, m, _, offer, to) =>
    {
        await Ui.UntilAsync(() => File.Exists(Path.Combine(to, "a.bin")) && offer.IsConnected, "the copy to begin");
        async Task<Window> CloseAsync()
        {
            var closing = w.Dispatcher.BeginInvoke(w.Close);   // Posted, because the question holds up its caller.
            Window? ask = null;
            await Ui.UntilAsync(() => (ask = Application.Current.Windows.OfType<Window>().SingleOrDefault(x => x.IsLoaded && x is not MainWindow)) is not null, "the question");
            Assert.Contains(WindowTests.All<TextBlock>(ask!), t => t.Text.Contains("Dragged files are still being copied"));
            return ask!;
        }
        (await CloseAsync()).Close();
        await Task.Delay(300);
        Assert.True(w.IsVisible && m.IsCopyingOut && offer.IsConnected);
        var quit = WindowTests.All<Button>(await CloseAsync()).Single(b => AutomationProperties.GetAutomationId(b) == "AnswerQuit");
        quit.RaiseEvent(new(ButtonBase.ClickEvent));
        await Ui.UntilAsync(() => !Application.Current.Windows.OfType<MainWindow>().Any(), "the window to close");
        Assert.False(m.IsCopyingOut || offer.IsConnected);
    });
}
