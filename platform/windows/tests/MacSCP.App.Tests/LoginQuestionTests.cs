using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MacSCP.App.Models;
using MacSCP.App.Views;
using MacSCP.Core.Sftp;
using MacSCP.Core.Sites;
using MacSCP.Core.Tests;

namespace MacSCP.App.Tests;

/// <summary>Servers that ask for more than a password, with the server of shared/test-server/otp-server.sh.</summary>
public sealed class LoginQuestionTests(TestServer server) : MainTestBase(server), IClassFixture<TestServer>
{
    private static Site Site(string user) => new() { Name = "Codes", Host = TestServer.Host, Port = OtpServer.Port, Username = user, Auth = SiteAuth.Password };

    [Fact]
    public async Task One_code_serves_the_list_and_the_queue_and_a_reconnect_asks_again()
    {
        var name = OtpServer.NewUser();
        try
        {
            await WithAsync(async (m, _) =>
            {
                List<LoginQuestion> asked = [];
                _dialogs.OnLogin = q => { asked.Add(q); return [OtpServer.Code]; };
                Directory.CreateDirectory(L("codes"));
                Assert.True(await m.ConnectAsync(Site(name) with { LocalDirectory = L("codes") }, TestServer.Password, false));
                for (int i = 0; i < 5; i++) File.WriteAllText(Path.Combine(L("codes"), $"f{i}"), "x");
                await m.Local.RefreshAsync();
                Assert.True(m.Transfer(m.Local, [.. m.Local.Rows]));
                await IdleAsync(m);
                Assert.All(m.Transfers.Rows, r => Assert.True(r.Job.State == Core.Transfers.TransferState.Done, r.Job.Reason));
                Assert.False(Assert.Single(asked).IsRepeated);

                OtpServer.Cut(name);
                await Ui.UntilAsync(() => { if (!m.Remote.IsBusy) m.Remote.RefreshAsync(); return m.IsLost; }, "the loss");
                _dialogs.OnLogin = q => { asked.Add(q); return null; };
                Assert.False(await m.ReconnectAsync());
                Assert.True(m.IsLost && !m.IsConnecting);   // Still offered.
                Assert.True(asked[1].IsRepeated);
                Assert.Empty(_dialogs.Errors);              // Who said no knows it.

                OtpServer.NewCode(name);
                _dialogs.OnLogin = q => { asked.Add(q); return [OtpServer.Code]; };
                Assert.True(await m.ReconnectAsync());
                Assert.Equal(3, asked.Count);
                Assert.Equal(5, m.Remote.Rows.Count(r => r.Name.StartsWith('f')));
                await m.DisconnectAsync();
                await Ui.UntilAsync(() => !OtpServer.IsConnected(name), "the server to see the end");
            }, connect: false);
        }
        finally { OtpServer.Remove(name); }
    }

    [Fact]
    public Task Saying_no_says_nothing_and_wrong_codes_do_not_ask_for_the_password() => WithAsync(async (m, _) =>
    {
        // FakeDialogs fails on a question for the password.
        _dialogs.OnLogin = _ => null;
        Assert.False(await m.ConnectAsync(Site("code"), TestServer.Password, false));
        Assert.Empty(_dialogs.Errors);
        _dialogs.OnLogin = _ => ["1"];
        Assert.False(await m.ConnectAsync(Site("code"), TestServer.Password, false));
        Assert.Contains("a code was too old or used before", Assert.Single(_dialogs.Errors));
        Assert.False(m.IsConnected || m.IsConnecting);
        // A wrong password alone is still asked for as always.
        var reasons = new List<string?>();
        _dialogs.OnSecret = r => { reasons.Add(r); return null; };
        Assert.False(await m.ConnectAsync(Site("code"), "wrong", false));
        Assert.Single(reasons);
    }, connect: false);

    [Fact]
    public async Task A_server_with_one_session_for_each_login_still_transfers()
    {
        var name = OtpServer.NewUser(single: true);
        try
        {
            await WithAsync(async (m, _) =>
            {
                List<bool> further = [];
                _dialogs.OnLogin = q => { further.Add(q.IsFurther); if (q.IsFurther) OtpServer.NewCode(name); return [OtpServer.Code]; };
                var files = Directory.CreateDirectory(L("single")).FullName;
                for (int i = 0; i < 5; i++) File.WriteAllText(Path.Combine(files, $"f{i}"), "x");
                Assert.True(await m.ConnectAsync(Site(name) with { LocalDirectory = files }, TestServer.Password, false));
                Assert.True(m.Transfer(m.Local, [.. m.Local.Rows]));
                await IdleAsync(m);
                Assert.All(m.Transfers.Rows, r => Assert.True(r.Job.State == Core.Transfers.TransferState.Done, r.Job.Reason));
                Assert.Equal([false, true], further);
                Assert.Empty(_dialogs.Errors);
            }, connect: false);
        }
        finally { OtpServer.Remove(name); }
    }

    [Fact]
    public async Task A_server_with_one_session_for_each_login_gives_dragged_files_while_a_transfer_runs()
    {
        var name = OtpServer.NewUser(single: true);
        try
        {
            await WithAsync(async (m, _) =>
            {
                int asked = 0;
                _dialogs.OnLogin = q => { asked++; OtpServer.NewCode(name); return [OtpServer.Code]; };
                using var line = new SlowLink(OtpServer.Port, 50_000_000);
                var files = Directory.CreateDirectory(L("single-drag")).FullName;
                File.WriteAllText(Path.Combine(files, "f"), "text");
                Assert.True(await m.ConnectAsync(Site(name) with { Port = line.Port, LocalDirectory = files }, TestServer.Password, false));
                Assert.True(m.Transfer(m.Local, [.. m.Local.Rows]));
                await IdleAsync(m);
                using (var big = File.Create(Path.Combine(files, "big"))) big.SetLength(50_000_000);
                await m.Local.RefreshAsync();
                await m.Remote.RefreshAsync();
                line.BytesPerSecond = 300_000;
                Assert.True(m.Transfer(m.Local, [Row(m.Local, "big")]));
                await Ui.UntilAsync(() => m.Transfers.Rows.Any(r => r.Job.State == Core.Transfers.TransferState.Running), "the transfer to run");
                await Ui.UntilAsync(() => asked == 2, "the login of the transfers");
                var offer = m.Offer([Row(m.Remote, "f")])!;
                var item = Assert.Single(await offer.ListAsync());
                var read = new byte[4];
                Assert.Equal(4, await Task.Run(() => offer.Open(item).Read(read)));
                Assert.Equal("text"u8.ToArray(), read);
                Assert.Equal(3, asked);
                Assert.Equal(Core.Transfers.TransferState.Running, m.Transfers.Rows.Single(r => r.Job.Name == "big").Job.State);
                offer.Rest();
            }, connect: false);
        }
        finally { OtpServer.Remove(name); }
    }

    /// <summary>The server sends the address of a page and waits 8 seconds, as if somebody logged in there.</summary>
    [Fact]
    public Task The_window_shows_what_a_server_says_while_it_waits() => WindowTests.WithAsync(L("window-says"), async (w, _, _) =>
    {
        var m = w.Current.Model;
        var view = w.Current.RemoteView;
        var (frame, text) = ((StackPanel)view.FindName("ServerSays"), (TextBox)view.FindName("ServerText"));
        var first = w.Dispatcher.InvokeAsync(() => m.ConnectAsync(Site("web"), TestServer.Password, false)).Task.Unwrap();
        Window? ask = null;
        await Ui.UntilAsync(() => (ask = Application.Current.Windows.OfType<Window>().FirstOrDefault(x => x is not MainWindow && x.IsLoaded)) is not null, "the question about the key");
        Assert.False(frame.IsVisible);
        WindowTests.All<Button>(ask!).Single(b => AutomationProperties.GetAutomationId(b) == "AnswerTrustonce").RaiseEvent(new(ButtonBase.ClickEvent));
        await Ui.UntilAsync(() => text.IsVisible, "the text");
        Assert.Equal(("To log in, open https://login.example.test/a1b2c3", true), (text.Text, text.IsReadOnly));
        Assert.True(await first);
        Assert.Null(m.ServerText);
        Assert.False(frame.IsVisible);

        var second = m.ConnectAsync(Site("web"), TestServer.Password, false);
        await Ui.UntilAsync(() => text.IsVisible, "the text again");
        text.Focus();
        text.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(text)!, 0, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent });   // Esc cancels from inside the text too.
        Assert.False(await second);
        Assert.True(m.ServerText is null && !frame.IsVisible);
        Assert.Single(Application.Current.Windows.OfType<Window>());
    });

    // "late" says only after the code that the password was wrong, and then asks for both again.
    [Theory]
    [InlineData("late", "wrong", null)]
    [InlineData("late", "wrong", "earlier")]
    [InlineData("code", TestServer.Password, null)]
    public Task A_password_that_was_corrected_in_a_question_is_not_saved(string user, string typed, string? earlier) => WithAsync(async (m, _) =>
    {
        var site = Site(user);
        m.Profile.Sites.Add(site, earlier);
        _dialogs.OnSecret = _ => (typed, true);
        _dialogs.OnLogin = q => [q.Prompts[0].Text.StartsWith("Password") ? TestServer.Password : OtpServer.Code];
        Assert.True(await m.ConnectAsync(site, "", true));   // Empty, so that it asks although one is saved.
        Assert.Equal(typed == "wrong" ? earlier : typed, m.Profile.Sites.Secret(site));
        Assert.Empty(_dialogs.Errors);
    }, connect: false);

    // ---- the real window

    private static async Task<Window> DialogAsync(string part)
    {
        Window? found = null;
        await Ui.UntilAsync(() => (found = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsLoaded && w is not MainWindow && WindowTests.All<FrameworkElement>(w).Any(e => AutomationProperties.GetAutomationId(e) == part))) is not null, part);
        return found!;
    }
    private static T Part<T>(Window w, string id) where T : FrameworkElement => WindowTests.All<T>(w).Single(e => AutomationProperties.GetAutomationId(e) == id);
    private static void Press(Window w, string id) => Part<Button>(w, id).RaiseEvent(new(ButtonBase.ClickEvent));

    [Fact]
    public Task The_window_shows_what_the_server_asks() => WindowTests.WithAsync(L("window-code"), async (w, _, _) =>
    {
        var connecting = w.Current.ConnectAsync((Site("code"), TestServer.Password, false));
        Press(await DialogAsync("AnswerTrustonce"), "AnswerTrustonce");
        var ask = await DialogAsync("LoginAnswer0");
        var said = WindowTests.All<TextBlock>(ask).Select(t => t.Text).ToList();
        Assert.Contains($"127.0.0.1:{OtpServer.Port} asks for more", said);
        var framed = WindowTests.All<TextBlock>(Part<Border>(ask, "FromServer")).Select(t => t.Text).ToList();
        Assert.Contains("Open the app on your phone.", framed);
        Assert.Contains("Verification code:", framed);
        var field = Part<TextBox>(ask, "LoginAnswer0");
        Assert.True(field.IsKeyboardFocusWithin);
        Assert.True(Part<Button>(ask, "AnswerLogin").IsDefault && Part<Button>(ask, "AnswerCancel").IsCancel);
        field.Text = "000000";
        Press(ask, "AnswerLogin");

        await Ui.UntilAsync(() => !ask.IsVisible, "the first question to close");
        ask = await DialogAsync("LoginAnswer0");   // Wrong, so the password and the code once more.
        Assert.Contains("It did not accept the last login. Try again.", WindowTests.All<TextBlock>(ask).Select(t => t.Text));
        Part<PasswordBox>(ask, "LoginAnswer0").Password = TestServer.Password;
        Press(ask, "AnswerLogin");
        await Ui.UntilAsync(() => !ask.IsVisible, "the second question to close");
        ask = await DialogAsync("LoginAnswer0");
        Part<TextBox>(ask, "LoginAnswer0").Text = OtpServer.Code;
        Press(ask, "AnswerLogin");
        Assert.True(await connecting);
        Assert.Equal("/home/code", w.Current.Model.Remote.Path);
    });

    [Fact]
    public Task The_window_says_why_it_asks_once_more() => WindowTests.WithAsync(L("window-further"), async (w, _, _) =>
    {
        var asked = new Dialogs(w).AnswerAsync(new("server", "", "", [new("Code:", true)], false, false) { IsFurther = true }, CancellationToken.None);
        var ask = await DialogAsync("LoginAnswer0");
        Assert.Contains(WindowTests.All<TextBlock>(ask), t => t.Text.StartsWith("It allows one session for each login"));
        Press(ask, "AnswerCancel");
        if (ask.IsVisible) ask.Close();
        Assert.Null(await asked);
    });

    [Fact]
    public Task Stopping_the_connection_takes_the_question_away() => WindowTests.WithAsync(L("window-stop"), async (w, _, _) =>
    {
        var connecting = w.Current.ConnectAsync((Site("code"), TestServer.Password, false));
        Press(await DialogAsync("AnswerTrustonce"), "AnswerTrustonce");
        var ask = await DialogAsync("LoginAnswer0");
        await w.Current.Model.CancelConnectingAsync();
        Assert.False(await connecting);
        await Ui.UntilAsync(() => !ask.IsVisible, "the question to close");
        Assert.Single(Application.Current.Windows.OfType<Window>());
    });
}
