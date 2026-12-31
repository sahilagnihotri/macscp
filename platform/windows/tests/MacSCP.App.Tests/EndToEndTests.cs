using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using MacSCP.Core.Tests;

namespace MacSCP.App.Tests;

/// <summary>
/// Starts the real program and works its real windows from outside, as a screen reader does, with the disposable server.
/// Never uses the mouse or the keyboard of the PC. Nothing local is deleted.
/// MACSCP_EXE tests another build, for example the installed one. MACSCP_PICTURES is a folder for pictures of the windows.
/// </summary>
public sealed class EndToEndTests(TestServer server) : IClassFixture<TestServer>
{
    [Fact]
    public async Task A_first_session_from_login_to_quit()
    {
        var files = Directory.CreateDirectory(Path.Combine(server.Local, "files")).FullName;
        var profile = Path.Combine(server.Local, "profile");
        for (int i = 1; i <= 4; i++) File.WriteAllBytes(Path.Combine(files, $"report {i}.pdf"), TestServer.Bytes(40_000 * i, i));
        TestServer.Shell($"printf remote > {server.Remote}/notes.txt");

        using var app = new Driver(profile);
        await app.PutAsync("Host", TestServer.Host);
        await app.PutAsync("Port", TestServer.Port.ToString());
        await app.PutAsync("Username", TestServer.User);
        await app.PutAsync("Secret", TestServer.Password);
        await app.PutAsync("RemoteDirectory", server.Remote);
        await app.PutAsync("LocalDirectory", files);
        app.Picture("login");
        await app.ClickAsync("Login");
        await app.FindAsync("AnswerTrustonce");
        app.Picture("host key");
        await app.ClickAsync("AnswerTrustonce");
        await app.RowAsync("RemoteList", "notes.txt");

        // Several files at once.
        await app.SelectAsync("LocalList", "report 1.pdf", "report 2.pdf", "report 3.pdf");
        await app.UntilAsync(async () => (await app.TextAsync("LocalStatus")).StartsWith("3 of 4 selected"), "three selected files");
        await app.ClickAsync("ToolUpload");
        for (int i = 1; i <= 3; i++) await app.RowAsync("RemoteList", $"report {i}.pdf");
        await app.UntilAsync(() => Task.FromResult(TestServer.Shell($"cat '{server.Remote}/report 3.pdf' | wc -c") == "120000"), "the last upload");
        for (int i = 1; i <= 3; i++)
            Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(files, $"report {i}.pdf")))),
                         TestServer.Shell($"sha256sum '{server.Remote}/report {i}.pdf'").Split(' ')[0]);
        app.Picture("main");

        // The same names again: one question, one answer for all of them.
        TestServer.Shell($"cd {server.Remote} && for i in 1 2 3; do printf changed > \"report $i.pdf\"; done");
        await app.ClickAsync("ToolUpload");
        await app.FindAsync("ForAll");
        app.Picture("conflict");
        ((TogglePattern)(await app.FindAsync("ForAll")).GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        await app.ClickAsync("AnswerSkip");
        await app.GoneAsync("ForAll");
        await app.UntilAsync(async () => (await app.FindAsync("QueuePause")).Current.IsEnabled == false, "the queue to end");
        Assert.Equal("changedchangedchanged", TestServer.Shell($"cat {server.Remote}/report*"));

        // Download, rename and delete on the server.
        await app.SelectAsync("RemoteList", "notes.txt");
        await app.ClickAsync("ToolDownload");
        await app.RowAsync("LocalList", "notes.txt");
        await app.UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(files, "notes.txt"))), "the download");
        Assert.Equal("remote", File.ReadAllText(Path.Combine(files, "notes.txt")));

        await app.SelectAsync("RemoteList", "notes.txt");
        await app.ClickAsync("ToolRename");
        await app.PutAsync("Text", "read me.txt");
        app.Picture("rename");
        await app.ClickAsync("AnswerRename");
        await app.RowAsync("RemoteList", "read me.txt");
        await app.SelectAsync("RemoteList", "read me.txt");
        await app.ClickAsync("ToolProperties");
        await app.PutAsync("Octal", "600");
        app.Picture("properties");
        await app.ClickAsync("AnswerChangerights");
        await app.UntilAsync(() => Task.FromResult(TestServer.Shell($"stat -c %a '{server.Remote}/read me.txt'") == "600"), "the new rights");

        await app.SelectAsync("RemoteList", "read me.txt");
        await app.ClickAsync("ToolDelete");
        await app.FindAsync("AnswerDelete");
        app.Picture("delete");
        await app.ClickAsync("AnswerCancel");
        await app.GoneAsync("AnswerDelete");
        TestServer.Shell($"test -f '{server.Remote}/read me.txt'");
        await app.ClickAsync("ToolDelete");
        await app.ClickAsync("AnswerDelete");
        await app.UntilAsync(() => Task.FromResult(TestServer.Shell($"ls {server.Remote} | wc -l") == "3"), "the deletion");

        Assert.Equal(0, await app.QuitAsync());
        // Trusted once and a password not saved: neither leaves a trace.
        foreach (var f in Directory.GetFiles(profile, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(TestServer.Password, File.ReadAllText(f));
            Assert.False(Path.GetFileName(f) == "known_hosts" && new FileInfo(f).Length > 0, "The key was stored");
        }
        Assert.Contains("files", File.ReadAllText(Directory.GetFiles(profile, "*state*", SearchOption.AllDirectories).Single()));
    }

    private sealed class Driver : IDisposable
    {
        private readonly Process _process;
        private readonly Task<string> _errors;
        public Driver(string profile)
        {
            var exe = Environment.GetEnvironmentVariable("MACSCP_EXE") is { Length: > 0 } other ? other : Path.Combine(AppContext.BaseDirectory, "MacSCP.exe");
            _process = Process.Start(new ProcessStartInfo(exe, ["--profile", profile]) { RedirectStandardError = true })!;
            _errors = _process.StandardError.ReadToEndAsync();
        }

        public async Task UntilAsync(Func<Task<bool>> done, string what)
        {
            for (var end = DateTime.UtcNow.AddSeconds(20); ; await Task.Delay(60))
            {
                try { if (await done()) return; } catch (ElementNotAvailableException) { }   // It was redrawn meanwhile.
                if (_process.HasExited) Assert.Fail($"The app ended ({_process.ExitCode}) while waiting for {what}: {_errors.Result}");
                if (DateTime.UtcNow > end) { Picture("failure"); Assert.Fail("Waited in vain for " + what); }
            }
        }

        private AutomationElement? Look(string id)
        {
            foreach (AutomationElement w in AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, _process.Id)))
                if (w.FindFirst(TreeScope.Subtree, new PropertyCondition(AutomationElement.AutomationIdProperty, id)) is { } e) return e;
            return null;
        }

        public async Task<AutomationElement> FindAsync(string id)
        {
            AutomationElement? e = null;
            await UntilAsync(() => Task.FromResult((e = Look(id)) is not null), id);
            return e!;
        }

        public Task GoneAsync(string id) => UntilAsync(() => Task.FromResult(Look(id) is null), id + " to go away");
        public async Task PutAsync(string id, string text) => ((ValuePattern)(await FindAsync(id)).GetCurrentPattern(ValuePattern.Pattern)).SetValue(text);
        public async Task<string> TextAsync(string id) => (await FindAsync(id)).Current.Name;

        public async Task ClickAsync(string id)
        {
            await UntilAsync(async () => (await FindAsync(id)).Current.IsEnabled, id + " to be enabled");
            ((InvokePattern)(await FindAsync(id)).GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }

        public async Task<AutomationElement> RowAsync(string list, string name)
        {
            AutomationElement? row = null;
            await UntilAsync(async () => (row = (await FindAsync(list)).FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.NameProperty, name))) is not null, $"{name} in {list}");
            return row!;
        }

        public async Task SelectAsync(string list, params string[] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                var item = (SelectionItemPattern)(await RowAsync(list, names[i])).GetCurrentPattern(SelectionItemPattern.Pattern);
                if (i == 0) item.Select(); else item.AddToSelection();
            }
            (await FindAsync(list)).SetFocus();
        }

        public async Task<int> QuitAsync()
        {
            await ClickAsync("KeyQuit");
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await _process.WaitForExitAsync(limit.Token);
            Assert.Equal("", await _errors);
            return _process.ExitCode;
        }

        /// <summary>Pictures of our own windows only, never of the screen.</summary>
        public void Picture(string name)
        {
            if (Environment.GetEnvironmentVariable("MACSCP_PICTURES") is not { Length: > 0 } folder) return;
            Thread.Sleep(400);
            Directory.CreateDirectory(folder);
            _process.Refresh();
            int n = 0;
            foreach (AutomationElement w in AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, _process.Id)))
                foreach (var e in new[] { w }.Concat(w.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window)).Cast<AutomationElement>()))
                {
                    var (h, r) = ((IntPtr)e.Current.NativeWindowHandle, e.Current.BoundingRectangle);
                    if (h == 0 || r.IsEmpty) continue;
                    var screen = GetDC(0); var dc = CreateCompatibleDC(screen); var bitmap = CreateCompatibleBitmap(screen, (int)r.Width, (int)r.Height);
                    var old = SelectObject(dc, bitmap);
                    PrintWindow(h, dc, 2);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, default, BitmapSizeOptions.FromEmptyOptions())));
                    using (var file = File.Create(Path.Combine(folder, $"{name}{(n++ == 0 ? "" : $" {n}")}.png"))) png.Save(file);
                    SelectObject(dc, old); DeleteObject(bitmap); DeleteDC(dc); ReleaseDC(0, screen);
                }
        }

        public void Dispose() { if (!_process.HasExited) _process.Kill(); _process.Dispose(); }

        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    }
}
