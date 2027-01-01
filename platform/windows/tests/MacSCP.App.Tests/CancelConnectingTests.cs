using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MacSCP.App.Models;
using MacSCP.App.Views;
using MacSCP.Core.Sites;
using MacSCP.Core.Tests;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

/// <summary>Takes every call and never says a word.</summary>
internal sealed class SilentServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<TcpClient> _calls = [];
    public SilentServer() { _listener.Start(); _ = AcceptAsync(); }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int Calls { get { lock (_calls) return _calls.Count; } }
    private async Task AcceptAsync()
    {
        try { for (;;) { var c = await _listener.AcceptTcpClientAsync(); lock (_calls) _calls.Add(c); } }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }
    /// <summary>Ends when the app has closed its end of the last call.</summary>
    public async Task HungUpAsync()
    {
        TcpClient last; lock (_calls) last = _calls[^1];
        var buffer = new byte[4096];
        try { while (await last.GetStream().ReadAsync(buffer) > 0) { } } catch (IOException) { }
    }
    public void Dispose() { _listener.Stop(); lock (_calls) _calls.ForEach(c => c.Close()); }
}

/// <summary>The time limit for connecting is 10 seconds, and then a message opens. So a message, or a tab that waits for one, shows that the app did not stop by itself.</summary>
public sealed class CancelConnectingTests(TestServer server) : MainTestBase(server), IClassFixture<TestServer>
{
    private static Site Site(int port, string folder = "") => new() { Name = "Slow", Host = "127.0.0.1", Port = port, Username = TestServer.User, Auth = SiteAuth.Password, RemoteDirectory = folder };

    [Fact]
    public Task Stops_a_first_login_that_nobody_answers() => WithAsync(async (m, _) =>
    {
        using var silent = new SilentServer();
        await m.CancelConnectingAsync();   // Nothing to stop.
        var connecting = m.ConnectAsync(Site(silent.Port), TestServer.Password, false);
        Assert.Equal("Slow", m.ConnectingTo);
        await Ui.UntilAsync(() => silent.Calls == 1, "the call");
        await m.CancelConnectingAsync();
        Assert.False(await connecting);
        Assert.False(m.IsConnecting || m.IsConnected || m.IsLost || m.Remote.HasSource);
        Assert.Null(m.ConnectingTo);
        await silent.HungUpAsync();
        Assert.Empty(_dialogs.Errors);
        Assert.True(await m.ConnectAsync(Site(TestServer.Port), TestServer.Password, false));
    }, connect: false);

    // Logged in already, and then the server falls silent while its first folder is read.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stops_when_only_the_folder_is_missing(bool again)
    {
        using var proxy = new CuttableProxy();
        await WithAsync(async (m, _) =>
        {
            var folder = $"{server.Remote}/kept";
            TestServer.Shell($"mkdir -p {folder}");
            if (again)
            {
                Assert.True(await m.ConnectAsync(Site(proxy.Port, folder), TestServer.Password, false));
                proxy.Cut();
                await m.Remote.RefreshAsync();
                Assert.True(m.IsLost);
            }
            m.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainModel.IsConnected) && m.IsConnected || again && e.PropertyName == nameof(MainModel.IsLost) && !m.IsLost) proxy.Freeze(); };
            var connecting = again ? m.ReconnectAsync() : m.ConnectAsync(Site(proxy.Port, folder), TestServer.Password, false);
            await Ui.UntilAsync(() => m.IsConnected && !m.IsLost, "the login");
            var queue = m.Transfers.Queue;
            await m.CancelConnectingAsync();
            Assert.False(await connecting);
            Assert.False(m.IsConnecting);
            Assert.Equal((again, again), (m.IsConnected, m.IsLost));
            Assert.Equal(again ? queue : null, m.Transfers.Queue);
            Assert.Empty(_dialogs.Errors);
            if (!again) { Assert.False(m.Remote.HasSource); return; }
            proxy.Dispose();   // Lets go of the frozen lines.
            using var back = new CuttableProxy(port: proxy.Port);
            Assert.True(await m.ReconnectAsync());
            Assert.Equal(folder, m.Remote.Path);   // Not the home folder.
        }, connect: false);
    }

    [Fact]
    public async Task Stopping_a_reconnect_keeps_the_queue_and_the_offer()
    {
        using var proxy = new CuttableProxy();
        await WithAsync(async (m, _) =>
        {
            var (queue, path) = (m.Transfers.Queue, m.Remote.Path);
            proxy.Cut();
            await m.Remote.RefreshAsync();
            proxy.Freeze();
            var connecting = m.ReconnectAsync();
            await m.CancelConnectingAsync();
            Assert.False(await connecting);
            Assert.True(m.IsConnected && m.IsLost && !m.IsConnecting);
            Assert.Equal((queue, path), (m.Transfers.Queue, m.Remote.Path));
            Assert.Empty(_dialogs.Errors);
        }, s => s with { Port = proxy.Port });
    }

    // ---- the real window

    private static T Named<T>(MainWindow w, string name) => (T)w.Current.RemoteView.FindName(name);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task The_window_offers_it_as_a_button_and_as_Esc(bool key) => WindowTests.WithAsync(L("window-" + key), async (w, list, _) =>
    {
        using var silent = new SilentServer();
        var (box, empty) = (Named<Border>(w, "Connecting"), Named<StackPanel>(w, "Empty"));
        Assert.False(box.IsVisible);
        Assert.False(w.Current.Press(Key.Escape, 0));   // Not ours while nothing is connecting.
        var connecting = w.Current.ConnectAsync((Site(silent.Port), TestServer.Password, false));
        await Ui.UntilAsync(() => silent.Calls == 1 && box.IsVisible, "the call");
        Assert.False(empty.IsVisible);
        Assert.Equal("Connecting to Slow", Named<TextBlock>(w, "ConnectingText").Text);
        if (key) Assert.True(w.Current.Press(Key.Escape, 0));
        else Named<Button>(w, "CancelConnectingButton").RaiseEvent(new(ButtonBase.ClickEvent));
        Assert.False(await ServerWindowTests.EndAsync(connecting));
        await silent.HungUpAsync();
        Assert.True(empty.IsVisible && !box.IsVisible);
        Assert.True(list.IsKeyboardFocusWithin);
        Assert.Single(Application.Current.Windows.OfType<Window>());   // No message, no question.
        w.Current.LocalView.FocusPath();
        Assert.False(w.Current.Press(Key.Escape, 0));   // Still leaves the path box.
    });

    [Fact]
    public async Task The_window_offers_it_over_the_old_list_too()
    {
        using var proxy = new CuttableProxy();
        await WindowTests.WithAsync(L("window-again"), async (w, _, _) =>
        {
            var m = w.Current.Model;
            var site = Site(proxy.Port, server.Remote);
            var first = w.Dispatcher.InvokeAsync(() => m.ConnectAsync(site, TestServer.Password, false)).Task.Unwrap();
            Window? ask = null;
            await Ui.UntilAsync(() => (ask = Application.Current.Windows.OfType<Window>().FirstOrDefault(x => x is not MainWindow && x.IsLoaded)) is not null, "the question about the key");
            WindowTests.All<Button>(ask!).Single(b => AutomationProperties.GetAutomationId(b) == "AnswerTrustonce").RaiseEvent(new(ButtonBase.ClickEvent));
            Assert.True(await first);
            proxy.Cut();
            await m.Remote.RefreshAsync();
            var (box, offer) = (Named<Border>(w, "Connecting"), Named<Button>(w, "ReconnectButton"));
            Assert.True(offer.IsVisible && !box.IsVisible);
            proxy.Freeze();
            offer.RaiseEvent(new(ButtonBase.ClickEvent));
            await Ui.UntilAsync(() => box.IsVisible, "the box");
            Assert.False(offer.IsVisible);
            Named<Button>(w, "CancelConnectingButton").RaiseEvent(new(ButtonBase.ClickEvent));
            await Ui.UntilAsync(() => offer.IsVisible && !box.IsVisible, "the offer to come back");
            Assert.Equal(server.Remote, m.Remote.Path);
            Assert.Single(Application.Current.Windows.OfType<Window>());
        });
    }
}
