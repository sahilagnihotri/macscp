using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using MacSCP.Core.Sftp;
using MacSCP.Core.Sites;
using MacSCP.Core.Tests;

namespace MacSCP.App.Tests;

/// <summary>Files dragged from the real window to another program, as Explorer is one: the shell of Windows copies them in a process of its own.</summary>
public sealed class DragOutProcessTests(TestServer server) : IClassFixture<TestServer>
{
    /// <summary>Drags everything in the folder of the server to the other program, and returns when that has ended the copy.</summary>
    private Task DragAsync(string name, string prepare, Action<string> check, bool large = false) => WindowTests.WithAsync(Folder(name + "-profile"), async (w, _, _) =>
    {
        string there = $"{server.Remote}/{name}", to = Folder(name + "-to");
        TestServer.Shell($"mkdir {there} && cd {there} && {prepare}");
        var m = w.Current.Model;
        await using (var first = new SftpSession(server.Settings(prompter: new Prompter(HostKeyDecision.TrustAndSave)) with { KnownHostsPath = m.Profile.KnownHosts })) await first.ConnectAsync();
        Assert.True(await m.ConnectAsync(new() { Name = "Test", Host = TestServer.Host, Port = TestServer.Port, Username = TestServer.User, Auth = SiteAuth.Password, LocalDirectory = Folder(name + "-here"), RemoteDirectory = there }, TestServer.Password, false));
        await Ui.UntilAsync(() => m.Remote.Rows.Count > 1, "the folder of the server");
        ((ListView)w.Current.RemoteView.FindName("List")).SelectAll();
        try
        {
            using var other = await OtherProgram.StartAsync(to);
            OtherProgram.DropOn(w.Current.RemoteView.StartDrag);
            // The drag is over before the first file is asked for. A small copy can be over too when we look.
            await Ui.UntilAsync(() => Directory.EnumerateFileSystemEntries(to).Any(), "the other program to begin");
            if (large) Assert.True(m.IsCopyingOut, "The window stood still until the file was copied");
            await Ui.UntilAsync(() => !m.IsCopyingOut, "the other program to finish", 900);
            Assert.Null(m.Remote.Error);
            Assert.Empty(m.Transfers.Rows);
            await DragOutTests.NoShellWindowsAsync();   // Its progress is not shown by us.
            await Task.Run(() => check(to));
        }
        finally { await Task.Run(() => Directory.Delete(to, true)); TestServer.Shell($"rm -r {there}"); }   // Gigabytes: not only at the end of the class.
    });

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(server.Local, name)).FullName;

    [Fact]
    public Task Another_program_gets_a_tree() => DragAsync("tree", "mkdir -p sub/deep sub/empty && echo hello > sub/deep/h.txt && head -c 9000000 /dev/zero | tr '\\0' x > big.bin && touch none", to =>
    {
        Assert.Equal(["big.bin", "none", "sub", @"sub\deep", @"sub\deep\h.txt", @"sub\empty"], Directory.EnumerateFileSystemEntries(to, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(to, p)).Order(StringComparer.Ordinal));
        Assert.Equal("hello\n", File.ReadAllText(Path.Combine(to, @"sub\deep\h.txt")));
        var big = File.ReadAllBytes(Path.Combine(to, "big.bin"));
        Assert.True(big.Length == 9_000_000 && !big.AsSpan().ContainsAnyExcept((byte)'x'), "big.bin is not the same");
        // W-motw-drag: every file, although the list begins with a folder.
        Assert.All(Directory.EnumerateFiles(to, "*", SearchOption.AllDirectories), f => Assert.Contains("ZoneId=3", File.Exists(f + ":Zone.Identifier") ? File.ReadAllText(f + ":Zone.Identifier") : "no mark: " + f));
    });

    [Fact]
    public Task Another_program_marks_a_single_file_as_from_the_internet() => DragAsync("single", "echo hello > a.txt", to =>
    {
        Assert.Equal("hello\n", File.ReadAllText(Path.Combine(to, "a.txt")));
        Assert.Contains("ZoneId=3", File.ReadAllText(Path.Combine(to, "a.txt:Zone.Identifier")));
    });

    /// <summary>Zeros with a word on both sides of 2 and 4 GB and at the end. Takes no room on the server, but 4.3 GB here until the test has ended.
    /// That takes minutes, so only scripts/check-large-drag.ps1 makes it a test. The standard tests read such a file at a few places (DragOutTests).</summary>
#if LARGE_DRAG_CHECK
    [Fact]
#endif
#pragma warning disable xUnit1013
    public Task Another_program_gets_a_file_over_4_GB_whole()
    {
        const long size = (4L << 30) + 5_000_123;
        (long At, string Word)[] words = [(0, "start"), ((2L << 30) - 3, "two-gb"), ((4L << 30) - 3, "four-gb"), (size - 3, "end")];
        var prepare = $"truncate -s {size} huge.bin" + string.Concat(words.Select(w => $" && printf {w.Word} | dd of=huge.bin bs=1 seek={w.At} conv=notrunc 2>/dev/null"));
        return DragAsync("huge", prepare, to =>
        {
            using var file = File.OpenRead(Path.Combine(to, "huge.bin"));
            Assert.Equal(size, file.Length);
            var found = new SortedDictionary<long, byte>();
            var piece = new byte[1 << 20];
            for (long at = 0; at < size; at += piece.Length)
            {
                int n = file.ReadAtLeast(piece, piece.Length, throwOnEndOfStream: false);
                for (int i = 0, next; (next = piece.AsSpan(i, n - i).IndexOfAnyExcept((byte)0)) >= 0; i += next + 1)
                {
                    found[at + i + next] = piece[i + next];
                    Assert.True(found.Count < 100, $"Other contents near {at}");
                }
            }
            Assert.Equal(words.SelectMany(w => w.Word.Select((c, i) => (w.At + i, (byte)c))), found.Select(f => (f.Key, f.Value)));
        }, large: true);
    }
#pragma warning restore xUnit1013
}

/// <summary>This test program once more, as a window under the pointer that hands a drop to the shell of Windows. Only for one folder, and it ends with the test.</summary>
internal sealed class OtherProgram : IDisposable
{
    private const string Mark = "MACSCP_DROP_FOLDER";
    private readonly Process _process;
    private OtherProgram(Process process) => _process = process;

    public static async Task<OtherProgram> StartAsync(string folder)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment[Mark] = folder;
        var me = new OtherProgram(Process.Start(start)!);
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(Ui.Patience));
            var line = await me._process.StandardOutput.ReadLineAsync(limit.Token);
            if (line != "ready") Assert.Fail("The other program did not start: " + line + await me._process.StandardError.ReadToEndAsync(limit.Token));
            GetCursorPos(out long at);
            GetWindowThreadProcessId(WindowFromPoint(at), out int owner);
            Assert.Equal(me._process.Id, owner);   // Or the drop goes to somebody else.
            return me;
        }
        catch { me.Dispose(); throw; }
    }

    public void Dispose() { if (!_process.HasExited) _process.Kill(); _process.WaitForExit(); _process.Dispose(); }

    /// <summary>Begins a drag and lets go of the button. The mouse of the user is not touched: the button is down for this thread only, and only the window of the drag gets messages.
    /// Windows allows one drag at a time on the whole PC, so test programs that run side by side wait for each other.</summary>
    public static void DropOn(Action drag)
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
                else PostMessageW(info.Capture, i < 3000 ? 0x202 : 0x100, i < 3000 ? 0 : 27, 0);   // WM_LBUTTONUP, and Esc when that did not help.
            }
        });
        using var turn = new Mutex(false, @"Local\macscp-tests-drag");
        var keys = new byte[256]; keys[1] = 0x80;
        try
        {
            try { turn.WaitOne(); } catch (AbandonedMutexException) { }   // Its owner was stopped. The turn is ours.
            SetKeyboardState(keys);
            drag();
        }
        finally { SetKeyboardState(new byte[256]); turn.ReleaseMutex(); over.Set(); mouse.Wait(); }
    }

    /// <summary>In the other program: never comes back.</summary>
    [ModuleInitializer]
    internal static void Run()
    {
        if (Environment.GetEnvironmentVariable(Mark) is not { } folder) return;
        try
        {
            // Windows takes drops only on a thread like this. Another thread would wait for the end of this method.
            Thread.CurrentThread.TrySetApartmentState(ApartmentState.Unknown);
            Marshal.ThrowExceptionForHR(OleInitialize(0));
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(folder, 0, new("43826D1E-E718-42EE-BC55-A1E261C37BFE"), out nint item));
            Marshal.ThrowExceptionForHR(BindToHandler(item, new("3981E225-F559-11D3-8E3A-00C04F6837D5"), new("00000122-0000-0000-C000-000000000046"), out nint target));   // BHID_SFUIObject, IDropTarget
            GetCursorPos(out long at);
            nint window = CreateWindowExW(0x08000088, "STATIC", "MacSCP test", 0x90000100, (int)at - 100, (int)(at >> 32) - 100, 200, 200, 0, 0, 0, 0);   // Topmost, not activated, not in the taskbar. SS_NOTIFY: takes the mouse.
            if (window == 0) throw new InvalidOperationException("No window");
            Marshal.ThrowExceptionForHR(RegisterDragDrop(window, target));
            Console.Out.WriteLine("ready"); Console.Out.Flush();
            while (GetMessageW(out var message, 0, 0, 0) > 0) { TranslateMessage(in message); DispatchMessageW(in message); }
        }
        catch (Exception e) { Console.Error.WriteLine(e); }
        Environment.Exit(1);
    }

    private static unsafe int BindToHandler(nint item, Guid handler, Guid id, out nint result)
    {
        fixed (nint* r = &result) return ((delegate* unmanaged<nint, nint, Guid*, Guid*, nint*, int>)(*(void***)item)[3])(item, 0, &handler, &id, r);
    }

    private struct ThreadInput { public int Size, Flags; public nint Active, Focus, Capture, Menu, Move, Caret; public int Left, Top, Right, Bottom; }
    private struct Message { public nint Window; public uint What; public nint A, B; public uint Time; public long At; }
    [DllImport("ole32.dll")] private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] private static extern int RegisterDragDrop(nint window, nint target);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateItemFromParsingName(string path, nint context, in Guid id, out nint item);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint more, string kind, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("kernel32.dll")] private static extern int GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref ThreadInput info);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, int what, nint a, nint b);
    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] keys);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out long at);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(long at);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Message message, nint window, uint first, uint last);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(in Message message);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(in Message message);
}
