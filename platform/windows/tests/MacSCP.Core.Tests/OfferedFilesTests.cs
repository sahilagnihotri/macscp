using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Tests;

/// <summary>Files of the server that another program fetches after a drag.</summary>
public sealed class OfferedFilesTests(TestServer server) : IClassFixture<TestServer>
{
    private readonly ConcurrentQueue<string> _told = new();
    private int _connections;

    private string New(string name) { var path = $"{server.Remote}/{name}"; TestServer.Shell($"mkdir {path}"); return path; }

    private async Task<OfferedFiles> OfferAsync(string folder, int? port = null, TimeSpan? idle = null, Func<FileEntry, bool>? which = null, Func<ConnectionSettings, ConnectionSettings>? with = null)
    {
        var settings = server.Settings() with { Port = port ?? TestServer.Port };
        settings = with?.Invoke(settings) ?? settings;
        var list = (await server.Session.ListAsync(folder)).Where(which ?? (_ => true)).OrderBy(e => e.Name, StringComparer.Ordinal);
        return new(async ct =>
        {
            Interlocked.Increment(ref _connections);
            var s = new SftpSession(settings);
            try { await s.ConnectAsync(ct); return s; } catch { await s.DisposeAsync(); throw; }
        }, folder, list, _told.Enqueue) { IdleLimit = idle ?? TimeSpan.FromMinutes(5) };
    }

    private static byte[] All(OfferedStream s, int piece = 100_000)
    {
        var result = new MemoryStream(); var buffer = new byte[piece];
        for (int n; (n = s.Read(buffer)) > 0;) result.Write(buffer, 0, n);
        return result.ToArray();
    }

    private static async Task UntilAsync(Func<bool> done, string what)
    {
        for (var end = DateTime.UtcNow.AddSeconds(60); !done(); await Task.Delay(20)) if (DateTime.UtcNow > end) Assert.Fail("Waited in vain for: " + what);
    }

    [Fact]
    public async Task Lists_a_tree_after_the_drop_and_leaves_out_what_Windows_cannot_hold()
    {
        var folder = New("tree");
        var deep = string.Join('/', Enumerable.Repeat(new string('d', 90), 3));
        TestServer.Shell($"""
            cd {folder} && mkdir -p b/inner/empty {deep} && echo 1 > a.txt && echo 22 > b/x.txt && echo 333 > b/inner/y.txt && ln -s {folder} b/link && ln -s a.txt top && mkfifo b/pipe
            touch 'b/..\..\out' 'b/C:x' b/CON 'b/dot.' b/Twin b/twin 'b/\server' "$(printf 'b/new\nline')"
            """);
        var offer = await OfferAsync(folder);
        Assert.Equal(["a.txt", "b", new string('d', 90)], offer.Top.Select(i => i.Name));
        Assert.Equal(0, _connections);   // Dragging over windows asks the server nothing.
        Assert.Empty(_told);

        var all = await offer.ListAsync();
        Assert.Equal(["a.txt", "b", new string('d', 90), @"b\Twin", @"b\inner", @"b\x.txt", $@"{new string('d', 90)}\{new string('d', 90)}", @"b\inner\empty", @"b\inner\y.txt"], all.Select(i => i.Name));
        Assert.All(all, i => Assert.True(i.Name.Length <= OfferedFiles.MaxName && i.Name.Split('\\').All(n => WindowsNames.Problem(n) is null)));
        Assert.Equal(4, all[^1].Entry.Size);
        Assert.Same(all, await offer.ListAsync());
        Assert.Equal(1, _connections);
        var said = Assert.Single(_told);
        Assert.StartsWith("Not everything was copied. \"top\": a link, which is not followed; ", said);
        Assert.Contains(" more. 1 path is too long for Explorer, which takes at most 259 characters from a drag. ", said);
        offer.Rest();
    }

    [Fact]
    public async Task Long_paths_are_counted_and_the_queue_is_named_as_the_way_for_them()
    {
        var folder = New("long");
        string a = new('a', 120), b = new('b', 130), fits = new('c', 259 - 120 - 130 - 2);
        TestServer.Shell($"cd {folder} && mkdir -p {a}/{b} && touch {a}/{b}/{fits} {a}/{b}/{fits}1 {a}/{b}/{fits}2 && mkdir {a}/{b}/{fits}3 && touch {a}/{b}/{fits}3/not-counted");
        var offer = await OfferAsync(folder);
        Assert.Equal([a, $@"{a}\{b}", $@"{a}\{b}\{fits}"], (await offer.ListAsync()).Select(i => i.Name));
        Assert.Equal("Not everything was copied. 3 paths are too long for Explorer, which takes at most 259 characters from a drag. Copy the folder to the other pane, where long paths arrive too", Assert.Single(_told));
        offer.Rest();
    }

    [Fact]
    public async Task A_program_that_has_taken_the_files_copies_before_its_first_request()
    {
        var offer = await OfferAsync(New("taken"), idle: TimeSpan.FromSeconds(1));
        Assert.False(offer.IsInUse);
        offer.Taken();
        Assert.True(offer.IsInUse);
        await UntilAsync(() => !offer.IsInUse, "the idle limit");   // It never asked.
        Assert.Equal(0, _connections);
        await offer.EndAsync();
        offer.Taken();
        Assert.False(offer.IsInUse);
    }

    [Fact]
    public async Task The_program_that_took_the_files_knows_best_whether_it_still_copies()
    {
        var folder = New("taker");
        bool? copies = null;
        var offer = await OfferAsync(folder);
        offer.Taker = () => copies;
        await offer.ListAsync();
        Assert.True(offer.IsInUse);    // It cannot be told, so the last request counts.
        copies = false;
        Assert.False(offer.IsInUse);   // It has crashed.
        copies = true;
        offer.Rest();
        Assert.True(offer.IsInUse);    // It waits for its user.
        await offer.EndAsync();
        Assert.False(offer.IsInUse);
    }

    [Fact]
    public async Task A_list_that_cannot_be_had_is_told_once_and_not_after_the_users_own_no()
    {
        var refused = new List<string>();
        var kind = ErrorKind.ConnectionFailed;
        OfferedFiles New() => new(_ => throw new MacScpException(kind, "the reason"), "/none", [], _told.Enqueue) { NothingCopied = refused.Add };
        var offer = New();
        for (int i = 0; i < 2; i++) await Assert.ThrowsAsync<MacScpException>(() => offer.ListAsync());   // Explorer may try again.
        Assert.Equal(["the reason"], refused);
        Assert.Equal(["Nothing was copied. the reason", "Nothing was copied. the reason"], _told);
        kind = ErrorKind.LoginCancelled;
        await Assert.ThrowsAsync<MacScpException>(() => New().ListAsync());
        kind = ErrorKind.ConnectionFailed;
        offer = New();
        await offer.EndAsync();   // The user has disconnected.
        await Assert.ThrowsAsync<MacScpException>(() => offer.ListAsync());
        Assert.Single(refused);
    }

    [Fact]
    public async Task A_folder_that_may_not_be_read_is_named_and_the_rest_goes_on()
    {
        var folder = New("closed");
        TestServer.Shell($"cd {folder} && mkdir no yes && echo 1 > no/a && echo 1 > yes/a && chmod 000 no");
        var offer = await OfferAsync(folder);
        try { Assert.Equal(["no", "yes", @"yes\a"], (await offer.ListAsync()).Select(i => i.Name)); }
        finally { TestServer.Shell($"chmod 755 {folder}/no"); offer.Rest(); }
        Assert.Contains("\"no\": Permission denied", Assert.Single(_told));
    }

    [Fact]
    public async Task Takes_size_and_kind_from_the_moment_of_the_drop()
    {
        var folder = New("later");
        TestServer.Shell($"cd {folder} && echo 1 > grows && echo 1 > gone && echo secret > /tmp/w-secret-{server.Remote[^8..]} && echo 1 > swapped");
        var offer = await OfferAsync(folder);
        TestServer.Shell($"cd {folder} && echo 12345 > grows && rm gone swapped && ln -s /tmp/w-secret-{server.Remote[^8..]} swapped");
        try
        {
            var all = await offer.ListAsync();
            Assert.Equal(["gone", "grows", "swapped"], all.Select(i => i.Name));   // Still there, or nobody would hear that they did not arrive.
            Assert.Equal(6, all[1].Entry.Size);
            Assert.Equal("12345\n"u8.ToArray(), All(offer.Open(all[1])));
            Assert.Equal(ErrorKind.NoSuchFile, Assert.Throws<MacScpException>(() => All(offer.Open(all[0]))).Kind);
            Assert.Contains("is a link", Assert.Throws<MacScpException>(() => All(offer.Open(all[2]))).Message);
            Assert.Contains("is a link", _told.Last());
        }
        finally { TestServer.Shell($"rm /tmp/w-secret-{server.Remote[^8..]}"); offer.Rest(); }
    }

    [Fact]
    public async Task Reads_whole_files_and_from_any_place()
    {
        var folder = New("read"); var data = TestServer.Bytes(9_000_001);
        await server.Session.UploadAsync(server.LocalFile("read.bin", data), folder + "/a.bin");
        TestServer.Shell($"touch {folder}/empty");
        var offer = await OfferAsync(folder);
        var all = await offer.ListAsync();
        Assert.Equal(data, All(offer.Open(all[0]), 777_777));
        Assert.Empty(All(offer.Open(all[1])));
        var s = offer.Open(all[0]);
        var part = new byte[1000];
        Assert.Equal(1000, s.Read(part));
        s.Position = 5_000_000;
        Assert.Equal(1000, s.Read(part));
        Assert.Equal(data[5_000_000..5_001_000], part);
        s.Position = data.Length - 10;
        Assert.Equal(10, s.Read(part));   // Less than asked for only at the end.
        Assert.Equal(0, s.Read(part));
        s.Position = 0;
        Assert.Equal(data, All(s));
        Assert.Empty(_told);
        offer.Rest();
        Assert.False(offer.IsConnected);
    }

    [Fact]
    public async Task A_connection_that_breaks_is_an_error_and_the_next_read_goes_on_at_the_same_place()
    {
        var folder = New("cut"); var data = TestServer.Bytes(12_000_000);
        await server.Session.UploadAsync(server.LocalFile("cut.bin", data), folder + "/a.bin");
        using var proxy = new CuttableProxy();
        var offer = await OfferAsync(folder, proxy.Port);
        var s = offer.Open((await offer.ListAsync())[0]);
        var got = new byte[data.Length];
        Assert.Equal(1_000_000, s.Read(got.AsSpan(0, 1_000_000)));
        proxy.Cut();
        int at = 1_000_000;
        var e = Assert.Throws<MacScpException>(() => { for (int n; (n = s.Read(got.AsSpan(at, Math.Min(500_000, got.Length - at)))) > 0;) at += n; });
        Assert.True(OfferedFiles.IsBroken(e), e.Message);
        Assert.InRange(at, 1_000_000, 11_000_000);
        Assert.Contains("lost", _told.Last());
        for (int n; (n = s.Read(got.AsSpan(at, Math.Min(500_000, got.Length - at)))) > 0;) at += n;
        Assert.Equal(data, got);
        Assert.Equal(2, _connections);
        offer.Rest();
    }

    [Fact]
    public async Task What_changed_during_a_pause_is_not_joined_to_the_old_part()
    {
        var folder = New("pause"); var data = TestServer.Bytes(6_000_000);
        await server.Session.UploadAsync(server.LocalFile("pause.bin", data), folder + "/a.bin");
        var offer = await OfferAsync(folder, idle: TimeSpan.FromMilliseconds(400));
        var s = offer.Open((await offer.ListAsync())[0]);
        var got = new byte[data.Length];
        Assert.Equal(1000, s.Read(got.AsSpan(0, 1000)));
        await UntilAsync(() => !offer.IsConnected, "the unused connection to close");
        Assert.Equal(2000, s.Read(got.AsSpan(1000, 2000)));   // And opens again when somebody reads on.
        Assert.Equal(data[..3000], got[..3000]);
        await UntilAsync(() => !offer.IsConnected, "the unused connection to close again");
        TestServer.Shell($"echo more >> {folder}/a.bin");
        Assert.Contains("changed while it was read", Assert.Throws<MacScpException>(() => s.Read(got)).Message);
        Assert.Equal(10, offer.Open((await offer.ListAsync())[0]).Read(new byte[10]));   // Somebody who starts anew gets the new file.
        offer.Rest();
    }

    [Fact]
    public async Task Rest_ends_a_read_that_waits_for_the_server()
    {
        var folder = New("wait");
        await server.Session.UploadAsync(server.LocalFile("wait.bin", TestServer.Bytes(20_000_000)), folder + "/a.bin");
        using var proxy = new CuttableProxy();
        var offer = await OfferAsync(folder, proxy.Port, with: s => s with { OperationTimeout = TimeSpan.FromMinutes(10) });
        var s = offer.Open((await offer.ListAsync())[0]);
        Assert.Equal(10, s.Read(new byte[10]));
        proxy.Freeze();
        var reading = Task.Run(() => All(s));
        await Task.Delay(300);
        Assert.False(reading.IsCompleted);
        offer.Rest();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Empty(_told);   // That was wanted.
    }

    [Fact]
    public async Task Fetches_only_a_little_more_than_was_read()
    {
        var folder = New("ahead");
        await server.Session.UploadAsync(server.LocalFile("ahead.bin", TestServer.Bytes(40_000_000)), folder + "/a.bin");
        using var counter = new Counter();
        var offer = await OfferAsync(folder, counter.Port);
        var s = offer.Open((await offer.ListAsync())[0]);
        Assert.Equal(10, s.Read(new byte[10]));
        long before = -1;
        await UntilAsync(() => { long now = counter.Received; bool still = now == before && now > 4_000_000; before = now; if (!still) Thread.Sleep(300); return still; }, "the reading ahead to end");
        Assert.InRange(counter.Received, 4_000_000, 7_000_000);
        offer.Rest();
    }

    [Fact]
    public async Task A_file_that_gets_shorter_is_an_error_and_not_a_shorter_file()
    {
        var folder = New("shorter");
        await server.Session.UploadAsync(server.LocalFile("shorter.bin", TestServer.Bytes(40_000_000)), folder + "/a.bin");
        var offer = await OfferAsync(folder);
        var s = offer.Open((await offer.ListAsync())[0]);
        Assert.Equal(10, s.Read(new byte[10]));
        TestServer.Shell($"truncate -s 20000000 {folder}/a.bin");
        Assert.Contains("ended early", Assert.Throws<MacScpException>(() => All(s)).Message);
        Assert.Contains("ended early", _told.Last());
        offer.Rest();
    }

    [Fact]
    public async Task A_refused_login_is_tried_once()
    {
        var folder = New("login");
        TestServer.Shell($"cd {folder} && touch a b");
        var offer = await OfferAsync(folder, with: s => s with { Authentication = new Authentication.Password("wrong") });
        for (int i = 0; i < 3; i++) await Expect.Error(ErrorKind.AuthenticationFailed, () => offer.ListAsync());
        Assert.Equal(1, _connections);
        Assert.Contains("did not accept", _told.Last());
    }

    [Fact]
    public async Task Who_does_not_answer_the_server_is_not_asked_for_each_file()
    {
        int asked = 0;
        var offer = new OfferedFiles(_ => { asked++; throw new MacScpException(ErrorKind.LoginCancelled, "no"); }, "/none", [], _told.Enqueue);
        for (int i = 0; i < 3; i++) await Expect.Error(ErrorKind.LoginCancelled, () => offer.ListAsync());
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task Is_in_use_from_the_first_request_until_the_reader_ends_or_is_heard_of_no_more()
    {
        var folder = New("use");
        await server.Session.UploadAsync(server.LocalFile("use.bin", TestServer.Bytes(12_000_000)), folder + "/a.bin");
        using var proxy = new CuttableProxy();
        var offer = await OfferAsync(folder, proxy.Port, idle: TimeSpan.FromSeconds(3));
        Assert.False(offer.IsInUse);   // Only dragged so far.
        var s = offer.Open((await offer.ListAsync())[0]);
        Assert.True(offer.IsInUse);
        Assert.Equal(10, s.Read(new byte[10]));
        offer.Rest();                  // Explorer says that it has ended.
        Assert.False(offer.IsInUse);

        Assert.Equal(10, s.Read(new byte[10]));
        Assert.True(offer.IsInUse);
        proxy.Cut();
        Assert.Throws<MacScpException>(() => All(s));
        Assert.True(offer.IsInUse);    // Explorer now asks whether to try again.
        await UntilAsync(() => !offer.IsInUse, "the end of a reader that says nothing");

        var none = await OfferAsync(folder, with: x => x with { Authentication = new Authentication.Password("wrong") });
        await Expect.Error(ErrorKind.AuthenticationFailed, () => none.ListAsync());
        Assert.False(none.IsInUse);    // Nobody got a list, so nobody copies.
    }

    [Fact]
    public async Task After_the_end_a_reader_gets_an_error_and_nobody_logs_in_again()
    {
        var folder = New("end");
        await server.Session.UploadAsync(server.LocalFile("end.bin", TestServer.Bytes(20_000_000)), folder + "/a.bin");
        using var proxy = new CuttableProxy();
        var offer = await OfferAsync(folder, proxy.Port, with: s => s with { OperationTimeout = TimeSpan.FromMinutes(10) });
        var item = (await offer.ListAsync())[0];
        var s = offer.Open(item);
        Assert.Equal(10, s.Read(new byte[10]));
        proxy.Freeze();
        var reading = Task.Run(() => All(s));
        await Task.Delay(300);
        Assert.False(reading.IsCompleted);
        var ending = offer.EndAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(60)));
        proxy.Dispose();
        await ending;
        Assert.False(offer.IsInUse || offer.IsConnected);
        foreach (var later in new[] { s, offer.Open(item) }) Assert.Equal(ErrorKind.NotConnected, Assert.Throws<MacScpException>(() => later.Read(new byte[10])).Kind);
        Assert.Equal(1, _connections);
        Assert.False(offer.IsInUse);

        // Ended before the first request.
        var early = await OfferAsync(folder);
        await early.EndAsync();
        await Expect.Error(ErrorKind.NotConnected, () => early.ListAsync());
        Assert.Equal(1, _connections);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_connection_that_is_ready_after_the_end_is_closed(bool forGood)
    {
        var made = new TaskCompletionSource<SftpSession>(); var asked = new TaskCompletionSource<CancellationToken>();
        var offer = new OfferedFiles(ct => { asked.SetResult(ct); return made.Task; }, server.Remote, [], _told.Enqueue);
        var listing = offer.ListAsync();
        var ct = await asked.Task;
        if (forGood) await offer.EndAsync(); else offer.Rest();
        Assert.True(ct.IsCancellationRequested);   // A question for a code goes away too.
        var late = await server.ConnectAsync();
        made.SetResult(late);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listing);
        Assert.False(offer.IsInUse || offer.IsConnected);
        await UntilAsync(() => !late.IsConnected, "the late connection to close");
        Assert.Empty(_told);
    }

    /// <summary>Passes everything on and counts what the server sends.</summary>
    private sealed class Counter : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private long _received;
        public long Received => Interlocked.Read(ref _received);
        public int Port { get; }

        public Counter()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    var to = new TcpClient();
                    await to.ConnectAsync(TestServer.Host, TestServer.Port);
                    _ = PumpAsync(client, to, false); _ = PumpAsync(to, client, true);
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        }

        private async Task PumpAsync(TcpClient from, TcpClient to, bool count)
        {
            var buffer = new byte[65536];
            try
            {
                for (int n; (n = await from.GetStream().ReadAsync(buffer)) > 0; await to.GetStream().WriteAsync(buffer.AsMemory(0, n))) if (count) Interlocked.Add(ref _received, n);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
            from.Close(); to.Close();
        }

        public void Dispose() => _listener.Stop();
    }
}
