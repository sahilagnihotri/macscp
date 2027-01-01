using System.Runtime.InteropServices.ComTypes;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows;
using MacSCP.App.Models;
using MacSCP.App.Shell;
using MacSCP.Core.Sftp;
using MacSCP.Core.Sites;
using MacSCP.Core.Tests;
using MacSCP.Core.Transfers;
using IDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace MacSCP.App.Tests;

/// <summary>Files of the server on their way to Explorer: through the same COM calls, and with the shell of Windows itself as the target.</summary>
public sealed class DragOutTests(TestServer server) : IClassFixture<TestServer>
{
    private readonly List<string> _told = [];
    private readonly List<int> _askedOn = [];

    private string New(string name) { var path = $"{server.Remote}/{name}"; TestServer.Shell($"mkdir {path}"); return path; }
    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(server.Local, name)).FullName;

    private async Task<OfferedFiles> OfferAsync(string folder, int? port = null)
    {
        var settings = server.Settings() with { Port = port ?? TestServer.Port };
        return new(async ct =>
        {
            lock (_askedOn) _askedOn.Add(Environment.CurrentManagedThreadId);
            var s = new SftpSession(settings);
            try { await s.ConnectAsync(ct).ConfigureAwait(false); return s; } catch { await s.DisposeAsync(); throw; }
        }, folder, (await server.Session.ListAsync(folder)).OrderBy(e => e.Name, StringComparer.Ordinal), t => { lock (_told) _told.Add(t); });
    }

    // ---- as a program that takes the files

    private static FORMATETC Format(short format, TYMED medium, int index = -1) => new() { cfFormat = format, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = index, tymed = medium };

    private static unsafe List<(string Name, long? Size, uint Attributes, DateTime? Written)> Describe(IDataObject data)
    {
        var f = Format(VirtualFiles.Descriptor, TYMED.TYMED_HGLOBAL);
        data.GetData(ref f, out var medium);
        try
        {
            var m = (byte*)GlobalLock(medium.unionmember);
            var result = new List<(string, long?, uint, DateTime?)>();
            for (int i = 0; i < *(int*)m; i++)
            {
                var d = m + 4 + 592 * i;   // sizeof(FILEDESCRIPTORW)
                uint flags = *(uint*)d;
                Assert.Equal(0x80004004, flags & 0x80004004);   // FD_UNICODE, FD_PROGRESSUI, FD_ATTRIBUTES
                result.Add((new((char*)(d + 72)), (flags & 0x40) != 0 ? (long)*(uint*)(d + 64) << 32 | *(uint*)(d + 68) : null, *(uint*)(d + 36), (flags & 0x20) != 0 ? DateTime.FromFileTimeUtc(*(long*)(d + 56)) : null));
            }
            return result;
        }
        finally { ReleaseStgMedium(ref medium); }
    }

    private static IStreamOut Open(IDataObject data, int index)
    {
        var f = Format(VirtualFiles.Contents, TYMED.TYMED_ISTREAM, index);
        data.GetData(ref f, out var medium);
        Assert.Equal(TYMED.TYMED_ISTREAM, medium.tymed);
        try { return (IStreamOut)Marshal.GetObjectForIUnknown(medium.unionmember); } finally { ReleaseStgMedium(ref medium); }
    }

    private static unsafe (byte[] Data, int Result) ReadAll(IStreamOut s)
    {
        var all = new MemoryStream(); var piece = new byte[300_000];
        for (;;)
        {
            uint n; int result;
            fixed (byte* p = piece) result = s.Read(p, (uint)piece.Length, &n);
            all.Write(piece, 0, (int)n);
            if (result < 0 || n < piece.Length) return (all.ToArray(), result);
        }
    }

    private static unsafe (int Result, byte[] Data) ReadSome(IStreamOut s, int count)
    {
        var some = new byte[count]; uint n; int result;
        fixed (byte* p = some) result = s.Read(p, (uint)count, &n);
        return (result, some[..(int)n]);
    }

    private static unsafe (int Result, long At) Seek(IStreamOut s, long move, uint origin) { long at = -1; int result = s.Seek(move, origin, &at); return (result, at); }
    private static unsafe (int Result, long Read, long Written) CopyTo(IStreamOut s, nint other, long count) { long read, written; int result = s.CopyTo(other, count, &read, &written); return (result, read, written); }
    private static unsafe int Write(IStreamOut s) { byte b = 1; uint n; return s.Write(&b, 1, &n); }

    private static unsafe int[] Zones(IDataObject data)
    {
        var f = Format(VirtualFiles.Zone, TYMED.TYMED_HGLOBAL);
        data.GetData(ref f, out var m);
        try { return new Span<int>((void*)GlobalLock(m.unionmember), (int)GlobalSize(m.unionmember) / 4).ToArray(); } finally { ReleaseStgMedium(ref m); }
    }

    private static int CodeOf(Action action) { try { action(); return 0; } catch (Exception e) { return e.HResult; } }

    /// <summary>Through a reference as Explorer has one, not the object itself.</summary>
    private static IDataObject Outside(VirtualFiles files)
    {
        nint p = files.OnWorkers();
        try { return (IDataObject)Marshal.GetObjectForIUnknown(p); } finally { Marshal.Release(p); }
    }

    [Fact]
    public Task Hands_over_a_tree_the_way_Explorer_asks_for_it() => Ui.RunAsync(async () =>
    {
        var folder = New("com"); var big = TestServer.Bytes(5_000_000);
        await server.Session.UploadAsync(server.LocalFile("com.bin", big), folder + "/big.bin");
        TestServer.Shell($"cd {folder} && mkdir -p sub/deep && echo hello > sub/deep/h.txt && touch sub/none && ln -s {folder} sub/link && truncate -s 5000000001 huge && touch -d '2020-02-03 04:05:06' huge && touch 'x:y'");
        var offer = await OfferAsync(folder);
        var files = new VirtualFiles(offer);
        var data = Outside(files);
        Assert.NotSame(files, data);

        // While the mouse still moves: the names on screen, no contents, and nothing is asked of the server.
        var kinds = new FORMATETC[5]; var count = new int[1];
        data.EnumFormatEtc(DATADIR.DATADIR_GET).Next(5, kinds, count);
        Assert.Equal([VirtualFiles.Descriptor, VirtualFiles.Contents, VirtualFiles.Preferred, VirtualFiles.Zone], kinds.Take(count[0]).Select(k => k.cfFormat));
        Assert.All(kinds.Take(count[0]), k => Assert.Equal(0, data.QueryGetData(ref k)));
        var other = Format(15, TYMED.TYMED_HGLOBAL);   // CF_HDROP: there are no files on this PC to name.
        Assert.Equal(VirtualFiles.FormatError, data.QueryGetData(ref other));
        var wrong = Format(VirtualFiles.Contents, TYMED.TYMED_HGLOBAL, 0);
        Assert.Equal(VirtualFiles.MediumError, data.QueryGetData(ref wrong));
        Assert.Equal(["big.bin", "huge", "sub"], Describe(data).Select(d => d.Name));
        Assert.Equal(VirtualFiles.FormatError, CodeOf(() => Open(data, 0)));
        Assert.Equal([3, 3, 3], Zones(data));
        Assert.Empty(_askedOn);
        var preferred = Format(VirtualFiles.Preferred, TYMED.TYMED_HGLOBAL);
        data.GetData(ref preferred, out var copy);
        Assert.Equal(1, Marshal.ReadInt32(GlobalLock(copy.unionmember)));   // DROPEFFECT_COPY
        ReleaseStgMedium(ref copy);

        files.Dropped();
        var background = (IDataObjectAsyncCapability)data;
        background.GetAsyncMode(out int yes); Assert.NotEqual(0, yes);
        background.StartOperation(0);
        background.InOperation(out yes); Assert.NotEqual(0, yes);
        Assert.True(offer.IsInUse);   // Before the first request: closing the window now has to ask.
        Assert.Empty(_askedOn);
        var all = Describe(data);
        Assert.Equal(all.Select(_ => 3), Zones(data));
        Assert.Equal(["big.bin", "huge", "sub", @"sub\deep", @"sub\none", @"sub\deep\h.txt"], all.Select(d => d.Name));
        Assert.Equal([5_000_000, 5_000_000_001, null, null, 0, 6], all.Select(d => d.Size));
        Assert.Equal(new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc), all[1].Written);
        Assert.Equal([2, 3], all.Index().Where(x => (x.Item.Attributes & 0x10) != 0).Select(x => x.Index));
        // The server was asked by a worker, although this thread called. Otherwise the window would stand still meanwhile.
        Assert.DoesNotContain(Environment.CurrentManagedThreadId, _askedOn);
        Assert.Single(_askedOn);

        await Task.Run(() =>   // Explorer reads on a thread of its own.
        {
            var (got, end) = ReadAll(Open(data, 0));
            Assert.Equal(big, got); Assert.Equal(1, end);   // S_FALSE: the end, not an error.
            Assert.Equal("hello\n"u8.ToArray(), ReadAll(Open(data, 5)).Data);
            Assert.Empty(ReadAll(Open(data, 4)).Data);
            foreach (int bad in new[] { -1, 2, 6 }) Assert.Equal(VirtualFiles.IndexError, CodeOf(() => Open(data, bad)));
            var s = Open(data, 1);
            Assert.Equal(0, s.Stat(out var stat, 0)); Assert.Equal((5_000_000_001, "huge"), (stat.cbSize, stat.pwcsName));
            Assert.Equal((0, 5_000_000_000), Seek(s, -1, 2));
            Assert.Equal(new byte[1], ReadSome(s, 1).Data);
            Assert.True(Seek(s, -1, 0).Result < 0 && s.SetSize(0) < 0 && Write(s) < 0);
        });
        background.EndOperation(0, 0, 1);
        background.InOperation(out yes); Assert.Equal(0, yes);
        Assert.Contains("\"x:y\"", Assert.Single(_told));
    });

    [Fact]
    public Task A_stream_copies_itself_into_another() => Ui.RunAsync(async () =>
    {
        var folder = New("copyto"); var bytes = TestServer.Bytes(1_234_567);
        await server.Session.UploadAsync(server.LocalFile("copyto.bin", bytes), folder + "/a");
        var files = new VirtualFiles(await OfferAsync(folder)); files.Dropped();
        var data = Outside(files);
        var s = Open(data, -1);   // Some programs ask like this when there is only one.
        CreateStreamOnHGlobal(0, true, out nint memory);
        Assert.Equal((0, bytes.LongLength, bytes.LongLength), CopyTo(s, memory, -1));
        var target = (IStreamOut)Marshal.GetObjectForIUnknown(memory);
        Marshal.Release(memory);
        Seek(target, 0, 0);
        Assert.Equal(bytes, ReadAll(target).Data);
        ((IDataObjectAsyncCapability)data).EndOperation(0, 0, 1);
    });

    [Fact]
    public Task Refusals_and_a_lost_connection_are_error_codes() => Ui.RunAsync(async () =>
    {
        var folder = New("errors");
        await server.Session.UploadAsync(server.LocalFile("errors.bin", TestServer.Bytes(12_000_000)), folder + "/a.bin");
        TestServer.Shell($"cd {folder} && echo 1 > b.gone && echo 1 > c.closed && chmod 000 c.closed");
        using var proxy = await Task.Run(() => new CuttableProxy());   // Not on the UI thread, which waits in this test.
        var files = new VirtualFiles(await OfferAsync(folder, proxy.Port)); files.Dropped();
        var data = Outside(files);
        Assert.Equal(3, Describe(data).Count);
        TestServer.Shell($"rm {folder}/b.gone");
        await Task.Run(() =>
        {
            Assert.Equal(unchecked((int)0x80070002), ReadAll(Open(data, 1)).Result);
            Assert.Equal(unchecked((int)0x80070005), ReadAll(Open(data, 2)).Result);
            var s = Open(data, 0);
            Assert.Equal(0, ReadSome(s, 1000).Result);
            proxy.Cut();
            var (got, result) = ReadAll(s);
            Assert.Equal(unchecked((int)0x80070040), result);
            Assert.True(got.Length < 11_999_000);
        });
        ((IDataObjectAsyncCapability)data).EndOperation(result: unchecked((int)0x80004005), 0, 0);
        Assert.Contains("Permission denied", _told[^1]);
        // A server that cannot be reached at all.
        proxy.Dispose();
        var none = new VirtualFiles(await OfferAsync(folder, proxy.Port)); none.Dropped();
        Assert.Equal(unchecked((int)0x80070040), CodeOf(() => Describe(Outside(none))));
        Assert.Contains("Cannot connect", _told[^1]);
    });

    // ---- the shell of Windows as the target

    private static readonly SemaphoreSlim OneShell = new(1, 1);

    /// <summary>One at a time, because <see cref="Cancel"/> presses the button in every window the shell has open.</summary>
    internal static Task WithShellAsync(Func<Task> test) => Ui.RunAsync(async () =>
    {
        await OneShell.WaitAsync();
        try { await test(); }
        finally
        {
            for (int i = 0; i < 100 && Windows().Count > 0; i++) { Cancel(); await Task.Delay(100); }
            OneShell.Release();
        }
    });

    /// <summary>What Explorer calls when something is dropped on this folder.</summary>
    private static IDropTarget Target(string folder)
    {
        OleInitialize(0);
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(folder, 0, typeof(IShellItem).GUID, out var item));
        item.BindToHandler(0, new Guid("3981E225-F559-11D3-8E3A-00C04F6837D5"), typeof(IDropTarget).GUID, out var target);   // BHID_SFUIObject
        return (IDropTarget)target;
    }

    internal static int DropOn(string folder, VirtualFiles files)
    {
        nint data = files.OnWorkers();
        try
        {
            var target = Target(folder);
            int effect = 1;
            Assert.Equal(0, target.DragEnter(data, 1, 0, ref effect));
            Assert.Equal(1, effect);
            files.Dropped();
            effect = 1;
            Marshal.ThrowExceptionForHR(target.Drop(data, 0, 0, ref effect));
            return effect;
        }
        finally { Marshal.Release(data); }
    }

    internal static bool IsRunning(VirtualFiles files) { ((IDataObjectAsyncCapability)files).InOperation(out int yes); return yes != 0; }

    [Fact]
    public Task The_shell_copies_a_tree_into_a_folder() => WithShellAsync(async () =>
    {
        var folder = New("shell"); var big = TestServer.Bytes(20_000_000); var to = Folder("shell-to");
        await server.Session.UploadAsync(server.LocalFile("shell.bin", big), folder + "/big.bin");
        TestServer.Shell($"cd {folder} && mkdir -p sub/deep sub/empty && echo hello > sub/deep/h.txt && touch none && touch -d '2020-02-03 04:05:06' sub/deep/h.txt && ln -s ../big.bin sub/link && touch 'sub/..\\..\\out' 'sub/a:b'");
        var offer = await OfferAsync(folder);
        var files = new VirtualFiles(offer);
        Assert.Equal(1, DropOn(to, files));
        await Ui.UntilAsync(() => !IsRunning(files), "the shell to finish");
        Assert.Equal([@"big.bin", "none", "sub", @"sub\deep", @"sub\deep\h.txt", @"sub\empty"], Directory.EnumerateFileSystemEntries(to, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(to, p)).Order(StringComparer.Ordinal));
        Assert.Equal(big, File.ReadAllBytes(Path.Combine(to, "big.bin")));
        Assert.Equal("hello\n", File.ReadAllText(Path.Combine(to, @"sub\deep\h.txt")));
        Assert.Equal(new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc), File.GetLastWriteTimeUtc(Path.Combine(to, @"sub\deep\h.txt")));
        Assert.False(File.Exists(Path.Combine(server.Local, "out")));
        foreach (var file in Directory.EnumerateFiles(to, "*", SearchOption.AllDirectories)) Assert.Contains("ZoneId=3", File.ReadAllText(file + ":Zone.Identifier"));
        Assert.False(offer.IsConnected);
        Assert.DoesNotContain(Environment.CurrentManagedThreadId, _askedOn);
    });

    [Fact]
    public Task The_shell_asks_nothing_of_the_server_when_the_drag_only_passes() => WithShellAsync(async () =>
    {
        var folder = New("passes"); TestServer.Shell($"echo 1 > {folder}/a");
        var to = Folder("passes-to");
        var files = new VirtualFiles(await OfferAsync(folder));
        nint data = files.OnWorkers();
        var target = Target(to);
        int effect = 1;
        Assert.Equal(0, target.DragEnter(data, 1, 0, ref effect));
        Assert.Equal(1, effect);
        effect = 1; target.DragOver(1, 0, ref effect);
        target.DragLeave();
        Marshal.Release(data);
        Assert.Empty(_askedOn);
        Assert.Empty(Directory.EnumerateFileSystemEntries(to));
    });

    [Fact]
    public Task The_shell_shows_an_error_and_keeps_no_half_file() => WithShellAsync(async () =>
    {
        var folder = New("half"); var to = Folder("half-to");
        TestServer.Shell($"truncate -s 400000000 {folder}/a.bin");
        using var proxy = await Task.Run(() => new CuttableProxy());
        var files = new VirtualFiles(await OfferAsync(folder, proxy.Port));
        DropOn(to, files);
        await Ui.UntilAsync(() => File.Exists(Path.Combine(to, "a.bin")), "the shell to begin");
        proxy.Dispose();
        await Ui.UntilAsync(() => _told.Count > 0, "the error to be noticed");
        await Ui.UntilAsync(() => { Cancel(); return !IsRunning(files); }, "the shell to end");
        Assert.Empty(Directory.EnumerateFileSystemEntries(to));
    });

    [Fact]
    public Task Cancel_in_the_window_of_the_shell_stops_the_reading() => WithShellAsync(async () =>
    {
        var folder = New("cancel"); var to = Folder("cancel-to");
        TestServer.Shell($"truncate -s 4000000000 {folder}/a.bin");
        var offer = await OfferAsync(folder);
        var files = new VirtualFiles(offer);
        DropOn(to, files);
        await Ui.UntilAsync(() => Windows().Count > 0 && File.Exists(Path.Combine(to, "a.bin")), "the shell to begin");
        Assert.True(offer.IsConnected);
        await Ui.UntilAsync(() => { Cancel(); return !IsRunning(files); }, "the shell to end");
        Assert.False(offer.IsConnected);
        Assert.Empty(Directory.EnumerateFileSystemEntries(to));
        Assert.Empty(_told);
    });

    [Fact]
    public Task A_server_that_does_not_answer_holds_up_nobody() => WithShellAsync(async () =>
    {
        var folder = New("frozen"); var to = Folder("frozen-to");
        TestServer.Shell($"mkdir {folder}/sub");
        using var proxy = await Task.Run(() => new CuttableProxy());
        proxy.Freeze();
        var files = new VirtualFiles(await OfferAsync(folder, proxy.Port));
        DropOn(to, files);   // Comes back although the list of files cannot be had.
        Assert.True(IsRunning(files));
        Assert.Empty(_told);
        await Ui.UntilAsync(() => _told.Count > 0, "the time limit");
        await Ui.UntilAsync(() => { Cancel(); return !IsRunning(files); }, "the shell to end");
        Assert.Empty(Directory.EnumerateFileSystemEntries(to));
    });

    // ---- from the window

    /// <summary>The whole way with the drag of Windows, with a made up mouse button: the window is put where the pointer is.</summary>
    [Fact]
    public Task The_window_drags_to_its_other_pane_and_offers_files_to_others()
    {
        var profile = Folder("window-profile"); var here = Folder("window-here"); Folder(@"window-here\into");
        return WindowTests.WithAsync(profile, async (w, _, _) =>
        {
            var there = New("window");
            TestServer.Shell($"cd {there} && echo 1 > a.txt && mkdir sub && echo 2 > sub/b.txt && ln -s a.txt link");
            await using (var first = new SftpSession(server.Settings(prompter: new Prompter(HostKeyDecision.TrustAndSave)) with { KnownHostsPath = w.Current.Model.Profile.KnownHosts })) await first.ConnectAsync();
            var m = w.Current.Model;
            Assert.True(await m.ConnectAsync(new() { Name = "Test", Host = TestServer.Host, Port = TestServer.Port, Username = TestServer.User, Auth = SiteAuth.Password, LocalDirectory = here, RemoteDirectory = there }, TestServer.Password, false));
            var from = (ListView)w.Current.RemoteView.FindName("List"); var to = (ListView)w.Current.LocalView.FindName("List");
            await Ui.UntilAsync(() => m.Local.Rows.Any(r => r.Name == "into") && m.Remote.Rows.Count == 4 && to.ItemContainerGenerator.ContainerFromIndex(1) is ListViewItem { ActualWidth: > 0 }, "both folders");

            // Onto a folder in the list beside it: that is a job for the queue, as before.
            from.SelectAll();
            Under((ListViewItem)to.ItemContainerGenerator.ContainerFromItem(m.Local.Rows.Single(r => r.Name == "into")));
            Release(w.Current.RemoteView.StartDrag);
            await Ui.UntilAsync(() => m.Transfers.Rows.Count >= 4 && m.Transfers.Rows.All(r => r.Job.State is TransferState.Done or TransferState.Skipped or TransferState.Failed), "the queue");
            Assert.Equal("2\n", File.ReadAllText(Path.Combine(here, @"into\sub\b.txt")));
            Assert.Null(VirtualFiles.From);

            // Onto itself: nothing.
            int jobs = m.Transfers.Rows.Count;
            Under(from);
            Release(w.Current.RemoteView.StartDrag);
            await Task.Delay(300);
            Assert.Equal(jobs, m.Transfers.Rows.Count);

            // What another program gets from here.
            var to2 = Folder("window-out");
            var files = new VirtualFiles(m.Offer(m.Remote.Selected)!);
            await OneShell.WaitAsync();
            try { DropOn(to2, files); await Ui.UntilAsync(() => !IsRunning(files), "the shell to finish"); } finally { OneShell.Release(); }
            Assert.Equal("1\n", File.ReadAllText(Path.Combine(to2, "a.txt")));
            Assert.Equal("2\n", File.ReadAllText(Path.Combine(to2, @"sub\b.txt")));
            await Ui.UntilAsync(() => m.Remote.Error is not null, "the pane to say what is missing");
            Assert.Equal("Not everything was copied. \"link\": a link, which is not followed", m.Remote.Error);

            void Under(FrameworkElement what)
            {
                GetCursorPos(out var mouse);
                for (int i = 0; i < 2; i++)
                {
                    var middle = what.PointToScreen(new(what.ActualWidth / 2, what.ActualHeight / 2));
                    GetWindowRect(new WindowInteropHelper(w).Handle, out var at);
                    SetWindowPos(new WindowInteropHelper(w).Handle, -1, at.X + mouse.X - (int)middle.X, at.Y + mouse.Y - (int)middle.Y, 0, 0, 0x11);   // Topmost, not activated, same size.
                }
            }
        });
    }

    /// <summary>No mouse moves on the desktop of the tests, so the button is down for this thread only, and the window that follows the drag is told of moves and of the release. A drag that hangs gets Esc.</summary>
    private static void Release(Action drag)
    {
        uint thread = (uint)GetCurrentThreadId();
        using var over = new ManualResetEventSlim();
        var mouse = Task.Run(() =>
        {
            for (int i = 0; !over.Wait(20); i++)
            {
                var info = new ThreadInput { Size = Marshal.SizeOf<ThreadInput>() };
                if (!GetGUIThreadInfo(thread, ref info) || info.Capture == 0) continue;
                if (i < 10) PostMessageW(info.Capture, 0x200, 1, i);   // WM_MOUSEMOVE with the button down.
                else PostMessageW(info.Capture, i < 3000 ? 0x202 : 0x100, i < 3000 ? 0 : 27, 0);   // WM_LBUTTONUP, WM_KEYDOWN
            }
        });
        var keys = new byte[256]; keys[1] = 0x80; SetKeyboardState(keys);
        try { drag(); } finally { SetKeyboardState(new byte[256]); over.Set(); mouse.Wait(); }
    }

    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] keys);
    private struct ThreadInput { public int Size, Flags; public nint Active, Focus, Capture, Menu, Move, Caret; public Box At; }
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref ThreadInput info);
    private record struct Spot(int X, int Y);
    private record struct Box(int X, int Y, int Right, int Bottom);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Spot at);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Box at);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    // ---- windows of the shell

    /// <summary>The dialogs that the shell has open for this process: its progress and its errors.</summary>
    internal static List<string> Windows(Action<nint>? with = null)
    {
        var found = new List<string>();
        EnumDesktopWindows(0, (w, _) =>
        {
            int thread = GetWindowThreadProcessId(w, out int process);
            var name = new char[256];
            if (process != Environment.ProcessId || thread == GetCurrentThreadId() || !IsWindowVisible(w) || new string(name, 0, GetClassNameW(w, name, 256)) != "#32770") return true;
            found.Add(new string(name, 0, GetWindowTextW(w, name, 256)));
            with?.Invoke(w);
            return true;
        }, 0);
        return found;
    }

    internal static void Cancel() => Windows(w => PostMessageW(w, 0x111, 2, 0));   // WM_COMMAND, IDCANCEL

    private delegate bool Each(nint window, nint x);
    [DllImport("user32.dll")] private static extern bool EnumDesktopWindows(nint desktop, Each each, nint x);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint window, [Out] char[] text, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint window, [Out] char[] text, int size);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, int message, nint a, nint b);
    [DllImport("kernel32.dll")] private static extern int GetCurrentThreadId();
    [DllImport("ole32.dll")] private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
    [DllImport("ole32.dll")] private static extern int CreateStreamOnHGlobal(nint memory, bool free, out nint stream);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalSize(nint handle);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateItemFromParsingName(string path, nint context, in Guid id, out IShellItem item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { void BindToHandler(nint context, in Guid handler, in Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object result); }

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTarget
    {
        [PreserveSig] int DragEnter(nint data, uint keys, long at, ref int effect);
        [PreserveSig] int DragOver(uint keys, long at, ref int effect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop(nint data, uint keys, long at, ref int effect);
    }
}

/// <summary>Servers that ask for a one time code, with the server of shared/test-server/otp-server.sh.</summary>
public sealed class DragOutLoginTests(TestServer server) : MainTestBase(server), IClassFixture<TestServer>
{
    [Fact]
    public async Task Dragged_files_need_no_second_code()
    {
        var name = OtpServer.NewUser();
        try
        {
            await WithAsync(async (m, _) =>
            {
                int asked = 0;
                _dialogs.OnLogin = _ => { asked++; return [OtpServer.Code]; };
                Directory.CreateDirectory(L("drag-code"));
                File.WriteAllText(Path.Combine(L("drag-code"), "f"), "text");
                Assert.True(await m.ConnectAsync(new() { Name = "Codes", Host = TestServer.Host, Port = OtpServer.Port, Username = name, Auth = SiteAuth.Password, LocalDirectory = L("drag-code") }, TestServer.Password, false));
                Assert.True(m.Transfer(m.Local, [.. m.Local.Rows]));
                await IdleAsync(m);
                await m.Remote.RefreshAsync();
                var offer = m.Offer([.. m.Remote.Rows.Where(r => r.Name == "f")])!;
                var item = Assert.Single(await offer.ListAsync());
                var read = new byte[4];
                Assert.Equal(4, await Task.Run(() => offer.Open(item).Read(read)));
                Assert.Equal("text"u8.ToArray(), read);
                Assert.Equal(1, asked);
                offer.Rest();
                await m.DisconnectAsync();
                await Ui.UntilAsync(() => !OtpServer.IsConnected(name), "the server to see the end");
                Assert.Null(m.Offer([]));
            }, connect: false);
        }
        finally { OtpServer.Remove(name); }
    }
}

/// <summary>Leaving while the shell still copies what was dragged to it.</summary>
public sealed class DragOutEndingTests(TestServer server) : MainTestBase(server), IClassFixture<TestServer>
{
    private const string Title = "Dragged files are still being copied";

    /// <summary>A copy by the shell that lasts until the line gets faster.</summary>
    private Task WithCopyAsync(string name, Func<MainModel, VirtualFiles, OfferedFiles, SlowLink, string, Task> test) => DragOutTests.WithShellAsync(async () =>
    {
        using var line = new SlowLink(TestServer.Port, 100_000_000);
        await WithAsync(async (m, _) =>
        {
            var to = Directory.CreateDirectory(L(name)).FullName;
            TestServer.Shell($"truncate -s 50000000 {m.Remote.Path}/a.bin");
            await m.Remote.RefreshAsync();
            var offer = m.Offer([Row(m.Remote, "a.bin")])!;
            var files = new VirtualFiles(offer);
            Assert.False(MainModel.MustAsk([m]));   // Only offered.
            line.BytesPerSecond = 200_000;
            DragOutTests.DropOn(to, files);
            await Ui.UntilAsync(() => File.Exists(Path.Combine(to, "a.bin")), "the shell to begin");
            await test(m, files, offer, line, to);
        }, s => s with { Port = line.Port });
    });

    [Fact]
    public Task Leaving_during_the_copy_asks_and_no_lets_it_finish() => WithCopyAsync("ending-no", async (m, files, _, line, to) =>
    {
        var asked = new List<string>();
        _dialogs.OnConfirm = t => { asked.Add(t); return false; };
        Assert.False(m.ConfirmLeaving("Quit"));
        Assert.False(MainModel.ConfirmLeaving([m], _dialogs, "Close tab"));
        Assert.Equal([Title, Title], asked);
        Assert.Equal($"{Title}|The copy stops now, and what has not arrived must be dragged again.|Quit|True", _dialogs.Said.First());
        Assert.True(MainModel.MustAsk([m]));   // An upgrade waits too.

        line.BytesPerSecond = 100_000_000;
        await Ui.UntilAsync(() => !DragOutTests.IsRunning(files), "the shell to finish");
        Assert.Equal(50_000_000, new FileInfo(Path.Combine(to, "a.bin")).Length);
        Assert.True(m.ConfirmLeaving("Quit"));   // Not asked again.
        Assert.False(MainModel.MustAsk([m]));
        Assert.Equal(2, asked.Count);
    });

    [Fact]
    public Task Disconnecting_ends_the_copy() => WithCopyAsync("ending-yes", async (m, files, offer, _, to) =>
    {
        _dialogs.OnConfirm = _ => true;
        Assert.True(m.ConfirmLeaving("Disconnect"));
        Assert.True(offer.IsConnected);
        await m.DisconnectAsync();
        Assert.False(offer.IsConnected);   // Before the shell was told anything.
        Assert.False(MainModel.MustAsk([m]));
        await Ui.UntilAsync(() => { DragOutTests.Cancel(); return !DragOutTests.IsRunning(files); }, "the shell to end");
        Assert.Empty(Directory.EnumerateFileSystemEntries(to));
    });

    [Fact]
    public Task Cancel_in_the_window_of_the_shell_leaves_no_question() => WithCopyAsync("ending-cancel", async (m, files, _, _, _) =>
    {
        await Ui.UntilAsync(() => { DragOutTests.Cancel(); return !DragOutTests.IsRunning(files); }, "the shell to end");
        Assert.True(m.ConfirmLeaving("Quit"));   // FakeDialogs fails on a question.
        Assert.False(MainModel.MustAsk([m]));
    });

    [Fact]
    public Task Together_with_transfers_and_edits_it_is_one_question() => WithAsync(async (m, _) =>
    {
        TestServer.Shell($"printf 1 > {m.Remote.Path}/a");
        await m.Remote.RefreshAsync();
        using (var big = File.Create(Path.Combine(m.Local.Path, "up"))) big.SetLength(200_000_000);
        await m.Local.RefreshAsync();
        var offer = m.Offer([Row(m.Remote, "a")])!;
        await offer.ListAsync();
        Assert.True(m.Transfer(m.Local, [Row(m.Local, "up")]));
        await Ui.UntilAsync(() => m.Transfers.IsUnfinished, "the transfer in the list");
        await Ui.UntilAsync(() => m.Transfers.Rows.Count == 1, "its row");
        m.Transfers.Pause([m.Transfers.Rows[0]]);
        await Ui.UntilAsync(() => m.Transfers.Rows[0].Job.State == TransferState.Paused, "the pause");
        _dialogs.OnConfirm = _ => false;
        Assert.False(m.ConfirmLeaving("Quit"));
        Assert.Equal("Transfers are not finished|They stop now. What has arrived so far is kept, and after the next login to the same server they are in the list again, paused.\n\nDragged files are still being copied. The copy stops now, and what has not arrived must be dragged again.|Quit|True", Assert.Single(_dialogs.Said));

        // Whoever still holds the files after the end gets an error and no connection.
        await m.DisconnectAsync();
        var item = (await offer.ListAsync())[0];
        Assert.Equal(Core.ErrorKind.NotConnected, Assert.Throws<Core.MacScpException>(() => offer.Open(item).Read(new byte[1])).Kind);
        Assert.False(offer.IsConnected || MainModel.MustAsk([m]));
    });
}
