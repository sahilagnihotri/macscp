using System.Diagnostics;
using MacSCP.Core.Sftp;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Tests;

public sealed class Answers(params string?[] answers) : ILoginPrompter
{
    private readonly Queue<string?> _answers = new(answers);
    public List<LoginQuestion> Asked { get; } = [];
    public Func<Task> Before = () => Task.CompletedTask;
    public async Task<IReadOnlyList<string>?> AnswerAsync(LoginQuestion question, CancellationToken ct)
    {
        lock (Asked) Asked.Add(question);
        await Before();
        return _answers.TryDequeue(out var a) && a is not null ? [.. question.Prompts.Select(_ => a)] : null;
    }
}

public sealed class OneTimeCodeTests : IDisposable
{
    private readonly string _local = Directory.CreateTempSubdirectory("macscp-otp-").FullName;
    public void Dispose() => Directory.Delete(_local, true);

    private static async Task<SftpSession> LogInAsync(ConnectionSettings settings)
    {
        var s = new SftpSession(settings);
        try
        {
            await s.ConnectAsync(TestContext.Current.CancellationToken);
            Assert.Equal("/home/" + settings.Username, await s.RealPathAsync("."));
            return s;
        }
        catch { await s.DisposeAsync(); throw; }
    }

    [Fact]
    public async Task Answers_the_password_itself_and_asks_for_the_code()
    {
        var user = new Answers(OtpServer.Code);
        await using var s = await LogInAsync(OtpServer.Settings("code", user));
        var q = Assert.Single(user.Asked);
        Assert.Equal(new LoginPrompt("Verification code:", false), Assert.Single(q.Prompts));
        Assert.Equal("Open the app on your phone.", q.Instruction);
        Assert.Equal((false, false, $"127.0.0.1:{OtpServer.Port}"), (q.IsRefused, q.IsRepeated, q.Server));
        Assert.True(s.AskedUser);
        Assert.False(s.AskedPassword);
    }

    [Fact]
    public async Task A_refused_code_is_asked_again_with_the_password_but_not_for_ever()
    {
        var user = new Answers("000000", TestServer.Password, OtpServer.Code);
        await using (var s = await LogInAsync(OtpServer.Settings("code", user))) Assert.True(s.AskedPassword);
        Assert.Equal([false, true, true], user.Asked.Select(q => q.IsRefused));
        Assert.Equal(["Verification code:", "Password:", "Verification code:"], user.Asked.Select(q => q.Prompts[0].Text));
        Assert.True(user.Asked[1].Prompts[0].IsSecret);

        var wrong = new Answers([.. Enumerable.Repeat("hunter2", 50)]);
        var e = await Expect.Error(ErrorKind.AuthenticationFailed, () => LogInAsync(OtpServer.Settings("code", wrong)));
        Assert.InRange(wrong.Asked.Count, 2, 6);
        Assert.Contains("a code was too old or used before", e.Message);
        Assert.DoesNotContain("hunter2", e.ToString());
        Assert.DoesNotContain(TestServer.Password, e.ToString());
    }

    [Theory]
    [InlineData("key", "Verification code:", OtpServer.Code)]
    [InlineData("keypass", "Password", TestServer.Password)]
    public async Task A_key_and_then_something_more(string name, string prompt, string answer)
    {
        var user = new Answers(answer);
        await using (await LogInAsync(OtpServer.Settings(name, user, OtpServer.Key))) { }
        Assert.Equal(new LoginPrompt(prompt, true), Assert.Single(Assert.Single(user.Asked).Prompts));
    }

    [Fact]
    public async Task The_password_first_and_then_a_code()
    {
        var user = new Answers("1234");
        await using (await LogInAsync(OtpServer.Settings("pin", user))) { }
        Assert.Equal("PIN sent by mail:", Assert.Single(Assert.Single(user.Asked).Prompts).Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_real_google_authenticator(bool withKey)
    {
        var name = OtpServer.NewGoogleUser(withKey);
        try
        {
            var (code, emergency) = OtpServer.GoogleCodes(name);
            var authentication = withKey ? OtpServer.Key : null;
            var user = new Answers(code);
            await using (var opener = new SessionOpener(OtpServer.Settings(name, user, authentication)))
            {
                await using var list = await opener.OpenAsync(TestContext.Current.CancellationToken);
                await using var transfers = await opener.OpenAsync(TestContext.Current.CancellationToken);
                Assert.Equal("/home/" + name, await transfers.RealPathAsync("."));
                Assert.Equal(new LoginPrompt("Verification code:", true), Assert.Single(Assert.Single(user.Asked).Prompts));
            }
            // The module takes no code twice. The code for a lost phone is asked for in the same way.
            user = withKey ? new(code, emergency) : new(code, TestServer.Password, emergency);
            await using (await LogInAsync(OtpServer.Settings(name, user, authentication))) { }
            Assert.Equal(withKey ? [false, true] : [false, true, true], user.Asked.Select(q => q.IsRefused));
        }
        finally { OtpServer.Remove(name); }
    }

    [Fact]
    public async Task A_key_that_is_refused_leads_to_no_question()
    {
        var user = new Answers("x");
        var other = Path.Combine(_local, "other");
        using (var p = Process.Start("ssh-keygen", ["-q", "-t", "ed25519", "-N", "", "-f", other])) p.WaitForExit();
        var e = await Expect.Error(ErrorKind.AuthenticationFailed, () => LogInAsync(OtpServer.Settings("key", user, new Authentication.KeyFile(other))));
        Assert.Contains("did not accept the key", e.Message);
        // This one would take a password and a code instead of the key.
        e = await Expect.Error(ErrorKind.AuthenticationFailed, () => LogInAsync(OtpServer.Settings("code", user, new Authentication.KeyFile(other))));
        Assert.Contains("did not accept the key", e.Message);
        Assert.Empty(user.Asked);
    }

    [Fact]
    public async Task A_wrong_password_alone_is_not_asked_for_here()
    {
        // The app asks for it, because it can save it.
        var user = new Answers("x");
        await Expect.Error(ErrorKind.AuthenticationFailed, () => LogInAsync(new TestServer().Settings(new Authentication.Password("wrong")) with { LoginPrompter = user }));
        await Expect.Error(ErrorKind.AuthenticationFailed, () => LogInAsync(OtpServer.Settings("code", user, new Authentication.Password("wrong"))));
        Assert.Empty(user.Asked);
    }

    [Fact]
    public async Task Saying_no_ends_the_login()
    {
        var user = new Answers((string?)null);
        await Expect.Error(ErrorKind.LoginCancelled, () => LogInAsync(OtpServer.Settings("code", user)));
        Assert.Single(user.Asked);
        using var stop = new CancellationTokenSource();
        user = new(OtpServer.Code) { Before = async () => { stop.Cancel(); await Task.Yield(); } };
        await using var s = new SftpSession(OtpServer.Settings("code", user));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.ConnectAsync(stop.Token));
    }

    [Theory]
    [InlineData("code")]
    [InlineData("key")]
    public async Task With_nobody_to_ask_the_error_says_what_was_missing(string name)
    {
        var e = await Expect.Error(ErrorKind.AuthenticationFailed, () => LogInAsync(OtpServer.Settings(name, null, name == "key" ? OtpServer.Key : null)));
        Assert.Contains("asks for more than a password or a key", e.Message);
    }

    [Fact]
    public async Task Neither_the_user_nor_a_phone_is_hurried()
    {
        // Longer than the limit both before the answer, and after it.
        var user = new Answers("1") { Before = () => Task.Delay(3500) };
        await using (await LogInAsync(OtpServer.Settings("phone", user) with { ConnectTimeout = TimeSpan.FromSeconds(3) })) { }
    }

    [Fact]
    public async Task The_text_of_a_hostile_server_is_made_harmless()
    {
        var user = new Answers(OtpServer.Code);
        await using (await LogInAsync(OtpServer.Settings("rude", user))) { }
        var q = Assert.Single(user.Asked);
        Assert.DoesNotContain(q.Prompts[0].Text, c => char.IsControl(c) || c is '\u202E' or '\u202C');
        Assert.Contains("reversed", q.Prompts[0].Text);
        Assert.InRange(q.Instruction.Length, 1000, 1003);
        Assert.Equal("a b c\nd e...", LoginQuestion.Clean("a\tb\u2028c\nd\nefff", 9, 2));
        Assert.Equal("ab", LoginQuestion.Clean("\u200Ba\u2066b\uFEFF\n", 50));
    }

    [Theory]
    [InlineData("Password: ", true)]
    [InlineData("tester@host's password:", true)]
    [InlineData("Passwort:", true)]
    [InlineData("One-time password (OATH) for `x':", false)]
    [InlineData("Verification code: ", false)]
    [InlineData("New password: ", false)]
    [InlineData("OTP password: ", false)]
    [InlineData("Thanks for shopping here.\nPassword: ", true)]
    [InlineData("Passcode or option (1-3): ", false)]
    public void Only_a_question_for_the_password_gets_it(string text, bool isPassword)
    {
        Assert.Equal(isPassword, LoginConversation.IsPassword(new(text, true)));
        Assert.False(LoginConversation.IsPassword(new(text, false)));   // What is typed is shown, so it is no password.
    }

    [Fact]
    public async Task Two_questions_at_once_share_the_work_and_endless_ones_end()
    {
        var user = new Answers([.. Enumerable.Repeat("7", 50)]);
        var talk = new LoginConversation(OtpServer.Settings("x", user), "secret", false, _ => { });
        LoginPrompt[] both = [new("Password:", true), new("Code:", true)];
        Assert.Equal(["secret", "7"], await talk.AnswerAsync("", "", both, 1, TestContext.Current.CancellationToken));
        Assert.Equal("Code:", Assert.Single(user.Asked[0].Prompts).Text);
        Assert.Equal(["7", "7"], await talk.AnswerAsync("", "", both, 1, TestContext.Current.CancellationToken));   // The password only once.
        for (int i = 0; i < 30; i++) await talk.AnswerAsync("", "", both, 1, TestContext.Current.CancellationToken);
        Assert.Equal(10, user.Asked.Count);
    }

    // ---- several sessions of one login

    [Fact]
    public async Task One_code_is_enough_for_the_list_and_the_queue_until_the_connection_breaks()
    {
        var name = OtpServer.NewUser();
        var user = new Answers(OtpServer.Code, OtpServer.Code, null, null, null);
        await using var opener = new SessionOpener(OtpServer.Settings(name, user));
        var list = await opener.OpenAsync(TestContext.Current.CancellationToken);
        await using var queue = new TransferQueue(opener.OpenAsync, maxRetries: 0);
        void Send(int n)
        {
            var names = Enumerable.Range(0, 6).Select(i => $"f{n}-{i}").ToList();
            foreach (var f in names) File.WriteAllBytes(Path.Combine(_local, f), TestServer.Bytes(300_000));
            queue.Enqueue(names.Select(f => new TransferRequest(TransferDirection.Upload, Path.Combine(_local, f), $"/home/{name}/{f}", false)));
        }
        async Task IdleAsync() { while (!queue.IsIdle) await Task.Delay(20, TestContext.Current.CancellationToken); }
        try
        {
            Send(1);
            await IdleAsync();
            Assert.All(queue.Snapshot(), j => Assert.True(j.State == TransferState.Done, j.Reason));
            Assert.Single(user.Asked);
            await list.DisposeAsync();                       // The others go on without it.
            await using (var next = await opener.OpenAsync(TestContext.Current.CancellationToken)) Assert.Equal("/home/" + name, await next.RealPathAsync("."));

            OtpServer.Cut(name);
            await Task.Delay(500, TestContext.Current.CancellationToken);
            OtpServer.NewCode(name);
            Send(2);
            await IdleAsync();
            Assert.All(queue.Snapshot(), j => Assert.True(j.State == TransferState.Done, j.Reason));
            Assert.Equal([false, true], user.Asked.Select(q => q.IsRepeated));

            OtpServer.Cut(name);
            await Task.Delay(500, TestContext.Current.CancellationToken);
            Send(3);
            await IdleAsync();
            Assert.Equal(3, user.Asked.Count);               // One no is enough for both workers.
            Assert.DoesNotContain(queue.Snapshot(), j => j.State == TransferState.Queued);
        }
        finally { OtpServer.Remove(name); }
    }

    // Such a server lets nothing share the connection. One more login is enough for all transfers.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_server_with_one_session_for_each_login_asks_once_more(bool agrees)
    {
        var name = OtpServer.NewUser(single: true);
        var user = new Answers(OtpServer.Code, agrees ? OtpServer.Code : null, null, null);
        try
        {
            await using var opener = new SessionOpener(OtpServer.Settings(name, user));
            await using var list = await opener.OpenAsync(TestContext.Current.CancellationToken);
            OtpServer.NewCode(name);
            await using var queue = new TransferQueue(opener.OpenAsync, retryDelay: TimeSpan.FromMilliseconds(300), maxRetries: 50);   // The server frees a session a moment after it was closed.
            foreach (var turn in Enumerable.Range(0, 2))   // The workers let go of their session in between.
            {
                queue.Enqueue(Enumerable.Range(0, 5).Select(i =>
                {
                    var from = Path.Combine(_local, $"s{turn}-{i}");
                    File.WriteAllBytes(from, TestServer.Bytes(300_000));
                    return new TransferRequest(TransferDirection.Upload, from, $"/home/{name}/s{turn}-{i}", false);
                }));
                while (!queue.IsIdle) await Task.Delay(20, TestContext.Current.CancellationToken);
                if (!agrees) break;
            }
            if (agrees) Assert.All(queue.Snapshot(), j => Assert.True(j.State == TransferState.Done, j.Reason));
            else Assert.All(queue.Snapshot(), j => Assert.Contains("was cancelled", j.Reason));
            Assert.Equal([(false, false), (false, true)], user.Asked.Select(q => (q.IsRepeated, q.IsFurther)));
            Assert.Equal("/home/" + name, await list.RealPathAsync("."));   // The list is not harmed.
            if (!agrees) return;
            await queue.DisposeAsync();
            SftpSession? second = null;
            while (second is null)
            {
                try { second = await opener.OpenAsync(TestContext.Current.CancellationToken); }
                catch (MacScpException busy) when (busy.Kind == ErrorKind.ConnectionFailed) { await Task.Delay(100, TestContext.Current.CancellationToken); }
            }
            await using var _ = second;
            var e = await Expect.Error(ErrorKind.ConnectionFailed, () => opener.OpenAsync(TestContext.Current.CancellationToken));
            Assert.Contains("one session for each login", e.Message);   // Both are in use, and a third question would be too much.
            Assert.Equal(2, user.Asked.Count);
        }
        finally { OtpServer.Remove(name); }
    }

    [Theory]
    [InlineData(true)]    // The drag begins while a transfer runs.
    [InlineData(false)]   // A transfer begins while the drag uses its connection.
    public async Task With_one_session_for_each_login_a_drag_and_a_transfer_do_not_stop_each_other(bool transferFirst)
    {
        var name = OtpServer.NewUser(single: true);
        var user = new Answers([.. Enumerable.Repeat(OtpServer.Code, 9)]) { Before = () => { OtpServer.NewCode(name); return Task.CompletedTask; } };
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await using var opener = new SessionOpener(OtpServer.Settings(name, user));
            await using var list = await opener.OpenAsync(ct);
            await using var first = await opener.OpenAsync(ct);
            Assert.Equal(2, user.Asked.Count);
            if (!transferFirst)
            {
                await first.DisposeAsync();
                await Task.Delay(1000, ct);   // The server frees it a moment later.
            }
            await using var drag = await opener.OpenForDragAsync(ct);
            Assert.Equal(transferFirst ? 3 : 2, user.Asked.Count);   // What is free is used without a question.
            await using var transfer = transferFirst ? first : await opener.OpenAsync(ct);
            Assert.Equal((3, true), (user.Asked.Count, user.Asked[2].IsFurther));
            foreach (var s in new[] { list, drag, transfer }) Assert.Equal("/home/" + name, await s.RealPathAsync("."));
            // The second worker of the queue, and a second drag, do not ask.
            foreach (var open in new[] { opener.OpenAsync, (SessionFactory)opener.OpenForDragAsync })
                Assert.Contains("one session for each login", (await Expect.Error(ErrorKind.ConnectionFailed, () => open(ct))).Message);
            // The connection of the drag stays free for the next drag.
            await drag.DisposeAsync();
            await Task.Delay(1000, ct);
            await Expect.Error(ErrorKind.ConnectionFailed, () => opener.OpenAsync(ct));
            await using var next = await opener.OpenForDragAsync(ct);
            Assert.Equal("/home/" + name, await next.RealPathAsync("."));
            Assert.Equal(3, user.Asked.Count);
        }
        finally { OtpServer.Remove(name); }
    }

    /// <summary>The server sends the address of a page with the login, and then waits 8 seconds, as if somebody logged in there.</summary>
    [Fact]
    public async Task The_address_of_a_page_is_shown_and_gives_time_to_log_in_there()
    {
        var ct = TestContext.Current.CancellationToken;
        List<string> said = [];
        var settings = OtpServer.Settings("web", null) with { ConnectTimeout = TimeSpan.FromSeconds(5), ServerSays = t => { said.Add(t); return true; } };
        await using var opener = new SessionOpener(settings);
        await using var a = await opener.OpenAsync(ct);
        Assert.Equal(["To log in, open https://login.example.test/a1b2c3"], said);
        // The next session would need the page again, so it uses the same connection.
        Assert.True(opener.AsksUser);
        await using var b = await opener.OpenAsync(ct);
        Assert.Same(a.Shared, b.Shared);
        Assert.Single(said);

        // Nobody sees it, so the login does not wait for somebody.
        await using var unseen = new SftpSession(settings with { ServerSays = _ => false });
        Assert.Contains("in time", (await Expect.Error(ErrorKind.ConnectionFailed, () => unseen.ConnectAsync(ct))).Message);
    }

    [Fact]
    public async Task A_text_of_the_server_that_is_not_utf8_does_not_stop_the_login()
    {
        List<string> said = [];
        await using var s = new SftpSession(OtpServer.Settings("badtext", null) with { ServerSays = t => { said.Add(t); return true; } });
        await s.ConnectAsync(TestContext.Current.CancellationToken);
        Assert.Equal("/home/badtext", await s.RealPathAsync("."));
        Assert.Empty(said);
        Assert.False(s.AskedUser);
    }

    [Fact]
    public async Task What_is_said_without_a_question_is_passed_on_at_once()
    {
        var ct = TestContext.Current.CancellationToken;
        List<string> said = [];
        int more = 0;
        bool seen = true;
        var user = new Answers("7");
        var talk = new LoginConversation(OtpServer.Settings("x", user) with { ServerSays = t => { said.Add(t); return seen; } }, "secret", false, waiting => { if (!waiting) more++; });
        Assert.Equal([], await talk.AnswerAsync("Login", "Confirm on your\u202E phone\nnow", [], 1, ct));
        Assert.Equal((1, false), (more, talk.Asked));
        Assert.Equal(["Login\nConfirm on your phone\nnow"], said);
        talk.Hear("Authorised users only", mayWait: false);   // Sent to everybody, and no reason to wait.
        talk.Hear(" \n", mayWait: true);
        Assert.Equal((1, 2), (more, said.Count));
        talk.Hear("see HTTPS://x.test", mayWait: false);
        Assert.Equal(2, more);
        seen = false;
        await talk.AnswerAsync("", "again", [], 1, ct);
        Assert.Equal(2, more);
        seen = true;
        for (int i = 0; i < 30; i++) await talk.AnswerAsync("", "again", [], 1, ct);   // A server cannot hold the login for ever.
        Assert.Equal((8, 10), (more, said.Count));
        // It goes with the next question too, as before.
        Assert.Equal(["7"], await talk.AnswerAsync("", "", [new("Code", true)], 1, ct));
        Assert.StartsWith("Login\nConfirm on your phone", Assert.Single(user.Asked).Instruction);
    }

    [Fact]
    public async Task Servers_that_ask_nothing_keep_a_connection_for_each_session()
    {
        await using var opener = new SessionOpener(new TestServer().Settings());
        await using var a = await opener.OpenAsync(TestContext.Current.CancellationToken);
        await using var b = await opener.OpenAsync(TestContext.Current.CancellationToken);
        Assert.NotSame(a.Shared, b.Shared);
        Assert.False(opener.AsksUser);
    }

    [Fact]
    public async Task The_connection_closes_with_its_last_session()
    {
        var name = OtpServer.NewUser();
        try
        {
            var opener = new SessionOpener(OtpServer.Settings(name, new Answers(OtpServer.Code)));
            var a = await opener.OpenAsync(TestContext.Current.CancellationToken);
            var b = await opener.OpenAsync(TestContext.Current.CancellationToken);
            var link = a.Shared!;
            Assert.Same(link, b.Shared);
            await a.DisposeAsync(); await a.DisposeAsync();
            await opener.DisposeAsync();
            Assert.True(link.IsAlive);
            Assert.Equal("/home/" + name, await b.RealPathAsync("."));
            Assert.True(OtpServer.IsConnected(name));
            await b.DisposeAsync();
            Assert.False(link.IsAlive);
            for (var waited = Stopwatch.StartNew(); OtpServer.IsConnected(name); await Task.Delay(200, TestContext.Current.CancellationToken))
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "The server still has the connection.");
        }
        finally { OtpServer.Remove(name); }
    }
}
