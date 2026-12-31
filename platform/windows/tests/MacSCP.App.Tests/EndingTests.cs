using System.Runtime.InteropServices;
using System.Windows.Automation;
using MacSCP.Core.Tests;

namespace MacSCP.App.Tests;

/// <summary>Windows asks the real program to end, as an installer does for an upgrade.</summary>
public sealed class EndingTests(TestServer server) : IClassFixture<TestServer>
{
    [Fact]
    public async Task Windows_ends_the_app_only_when_nothing_is_lost()
    {
        var files = Directory.CreateDirectory(Path.Combine(server.Local, "files")).FullName;
        var profile = Path.Combine(server.Local, "profile");
        File.WriteAllBytes(Path.Combine(files, "big.bin"), TestServer.Bytes(20_000_000));
        TestServer.Shell($"printf first > {server.Remote}/site.conf");
        Directory.CreateDirectory(profile);   // An editor that ends at once.
        File.WriteAllText(Path.Combine(profile, "state.json"), System.Text.Json.JsonSerializer.Serialize(new { Editor = Path.Combine(Environment.SystemDirectory, "sort.exe") }));
        using var line = new SlowLink(TestServer.Port, 200_000);
        using var app = new Driver(profile);
        await app.PutAsync("Host", TestServer.Host);
        await app.PutAsync("Port", line.Port.ToString());
        await app.PutAsync("Username", TestServer.User);
        await app.PutAsync("Secret", TestServer.Password);
        await app.PutAsync("RemoteDirectory", server.Remote);
        await app.PutAsync("LocalDirectory", files);
        await app.ClickAsync("Login");
        await app.ClickAsync("AnswerTrustonce");
        await app.SelectAsync("LocalList", "big.bin");
        await app.ClickAsync("ToolUpload");
        await app.UntilAsync(() => Task.FromResult(TestServer.Shell($"ls {server.Remote}").Contains(".macscp-part")), "the upload to begin");

        Assert.False(app.AskToEnd());
        await app.FindAsync("AnswerQuit");
        app.Picture("quit for an upgrade");
        Assert.False(app.AskToEnd());   // The installer tries again: no second question.
        await app.ClickAsync("AnswerCancel");
        await app.GoneAsync("AnswerQuit");
        line.BytesPerSecond = 100_000_000;
        await app.UntilAsync(() => Task.FromResult(TestServer.Shell($"ls {server.Remote}") == "big.bin\nsite.conf"), "the upload that went on");
        Assert.Equal("20000000", TestServer.Shell($"stat -c %s {server.Remote}/big.bin"));

        await app.UntilAsync(async () => !(await app.FindAsync("QueuePause")).Current.IsEnabled, "the queue to end");

        // A file that is open in an editor counts too.
        await app.SelectAsync("RemoteList", "site.conf");
        await app.ClickAsync("KeyEdit");
        await app.UntilAsync(async () => (await app.TextAsync("EditState")).StartsWith("Open."), "the file in the editor");
        Assert.False(app.AskToEnd());
        await app.ClickAsync("AnswerCancel");
        await app.GoneAsync("AnswerQuit");
        await app.ClickAsync("EditStop");
        await app.GoneAsync("EditState");

        // Nothing to lose now: it agrees the first time, or an installer would give up.
        Assert.True(app.AskToEnd(), "Refused by " + app.Refused);
        Assert.Equal(0, await app.EndAsync());
        Assert.NotEmpty(Directory.GetFiles(profile, "*state*", SearchOption.AllDirectories));
    }
}

internal sealed partial class Driver
{
    /// <summary>Asks as the Restart Manager of Windows does: every window of the program, also those that are not visible, until one refuses.</summary>
    public bool AskToEnd()
    {
        var windows = new List<IntPtr>();
        EnumWindows((w, _) => { GetWindowThreadProcessId(w, out int id); if (id == _process.Id) windows.Add(w); return true; }, 0);
        const int query = 0x11, end = 0x16, closeApp = 1;
        foreach (var w in windows)
        {
            if (SendMessageTimeoutW(w, query, 0, closeApp, 0, 30_000, out var answer) == 0 || answer != 0 || !IsWindow(w)) continue;   // WPF closes its windows as soon as the first one has agreed.
            var name = new char[200];
            Refused = new string(name, 0, GetClassNameW(w, name, name.Length));
            return false;
        }
        foreach (var w in windows) SendMessageTimeoutW(w, end, 1, closeApp, 0, 30_000, out _);
        return true;
    }

    public async Task<int> EndAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(Ui.Patience));
        await _process.WaitForExitAsync(limit.Token);
        Assert.Equal("", await _errors);
        return _process.ExitCode;
    }

    /// <summary>The class of the window that refused, for the message of a failed test.</summary>
    public string Refused { get; private set; } = "";

    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    private delegate bool WindowCallback(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr window, [Out] char[] name, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr window, int message, IntPtr w, IntPtr l, uint flags, uint milliseconds, out IntPtr answer);
}
