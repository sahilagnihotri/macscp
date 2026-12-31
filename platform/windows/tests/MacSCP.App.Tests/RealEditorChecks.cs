using System.Diagnostics;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MacSCP.Core.Editing;
using MacSCP.Core.Tests;

namespace MacSCP.App.Tests;

/// <summary>
/// Saving from a real editor, with the app's own edit code and the disposable server. Not one of the standard tests, because
/// it needs the editor: scripts/check-editors.ps1 runs it.
/// Visual Studio Code gets folders of its own for settings and extensions, so it is a separate program that knows nothing of
/// the user's windows. It is worked through its own debugging port. No key is sent to Windows, so none can reach another window.
/// </summary>
public sealed class RealEditorChecks(TestServer server) : EditTestBase(server), IClassFixture<TestServer>
{
    // Only the script makes it a test. Otherwise each standard run would report a skipped one.
#if EDITOR_CHECK
    [Fact]
#endif
#pragma warning disable xUnit1013
    public Task Visual_Studio_Code_saves_reach_the_server() => WithAsync(async (m, _) =>
    {
        var code = Editors.Find().FirstOrDefault(e => e.Name == "Visual Studio Code");
        Assert.True(code is not null, "Visual Studio Code is not installed");
        TestServer.Shell($"printf 'first line\\n' > {m.Remote.Path}/site.conf");
        var row = await OpenAsync(m, "site.conf");
        var folder = L("vscode");
        Directory.CreateDirectory(Path.Combine(folder, "data", "User"));
        File.WriteAllText(Path.Combine(folder, "data", "User", "settings.json"), """
            { "telemetry.telemetryLevel": "off", "update.mode": "none", "extensions.autoUpdate": false, "workbench.startupEditor": "none", "workbench.enableExperiments": false,
              "chat.disableAIFeatures": true, "security.workspace.trust.enabled": false, "window.restoreWindows": "none", "npm.fetchOnlinePackageInfo": false }
            """);
        var info = new ProcessStartInfo(code.Program,
            ["--user-data-dir", Path.Combine(folder, "data"), "--extensions-dir", Path.Combine(folder, "extensions"), "--new-window", "--disable-extensions", "--skip-welcome",
             "--skip-release-notes", "--disable-telemetry", "--disable-updates", "--remote-debugging-port=0", row.LocalPath]) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("VSCODE_") || k == "ELECTRON_RUN_AS_NODE").ToList()) info.Environment.Remove(name);   // Set in a terminal of VS Code.
        using var process = Process.Start(info)!;
        process.OutputDataReceived += (_, _) => { }; process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine(); process.BeginErrorReadLine();
        try
        {
            using var page = await Page.OpenAsync(Path.Combine(folder, "data", "DevToolsActivePort"), "workbench.html");
            await page.UntilAsync("document.title.includes('site.conf') && !!document.querySelector('.monaco-editor .view-line') && document.querySelector('.view-lines').textContent.includes('first')", "the file in the editor");
            var before = File.GetCreationTimeUtc(row.LocalPath);
            foreach (var text in new[] { "typed in Code ", "and again " })
            {
                await page.UntilAsync("(() => { const e = document.querySelector('.monaco-editor .native-edit-context, .monaco-editor textarea'); e?.focus(); return !!e && document.activeElement === e; })()", "the keyboard in the editor");
                await page.TypeAsync(text);
                await page.UntilAsync($"document.querySelector('.view-lines').textContent.replaceAll('\\u00a0', ' ').includes('{text}')", "the typed text");
                await page.SaveAsync();
                await Ui.UntilAsync(() => Cat(row.RemotePath).Contains(text), $"\"{text}\" on the server. The row says: {row.State}", 120);
                await ShowsAsync(row, "Saved to the server at");
            }
            Assert.Equal("typed in Code and again first line", Cat(row.RemotePath));
            Assert.Empty(_dialogs.Said);
            Console.WriteLine($"Visual Studio Code {FileVersionInfo.GetVersionInfo(code.Program).ProductVersion}: both saves reached the server. It {(File.GetCreationTimeUtc(row.LocalPath) == before ? "writes into the same file" : "puts a new file in the place of the old one")}.");
        }
        finally
        {
            process.Kill(entireProcessTree: true);   // Only what was started here.
            await process.WaitForExitAsync();
            // Its helpers end a moment later, and hold their files until then.
            await Ui.UntilAsync(() =>
            {
                try { Directory.Delete(folder, true); return true; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
            }, "the editor to end");
        }
        m.Edits.Stop(row);
        await Ui.UntilAsync(() => !File.Exists(row.LocalPath), "the copy to go");
    });

    /// <summary>One page of a program built on Chromium, through the debugging port it was started with.</summary>
    private sealed class Page : IDisposable
    {
        private readonly ClientWebSocket _socket = new();
        private int _last;

        public static async Task<Page> OpenAsync(string portFile, string address)
        {
            using var http = new HttpClient();
            string? url = null;
            for (var end = DateTime.UtcNow.AddMinutes(3); url is null; await Task.Delay(200))
            {
                Assert.True(DateTime.UtcNow < end, "The editor did not open its window");
                try
                {
                    var port = int.Parse(File.ReadLines(portFile).First());
                    url = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list"))!.AsArray().Select(t => t!)
                        .FirstOrDefault(t => (string?)t["type"] == "page" && ((string?)t["url"])?.Contains(address) == true)?["webSocketDebuggerUrl"]?.GetValue<string>();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException) { }   // Not there yet.
            }
            var page = new Page();
            await page._socket.ConnectAsync(new(url), default);
            await page.AskAsync("Emulation.setFocusEmulationEnabled", new() { ["enabled"] = true });   // It behaves as if it had the focus, and leaves the real one alone.
            return page;
        }

        private async Task<JsonNode> AskAsync(string method, JsonObject arguments)
        {
            int id = ++_last;
            await _socket.SendAsync(Encoding.UTF8.GetBytes(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = arguments }.ToJsonString()), WebSocketMessageType.Text, true, default);
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            for (var buffer = new byte[1 << 16]; ;)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult part;
                do { part = await _socket.ReceiveAsync(buffer.AsMemory(), limit.Token); message.Write(buffer, 0, part.Count); } while (!part.EndOfMessage);
                var answer = JsonNode.Parse(message.ToArray())!;
                if ((int?)answer["id"] == id) return answer["error"] is { } error ? throw new InvalidOperationException($"{method}: {error.ToJsonString()}") : answer["result"]!;
            }
        }

        public async Task UntilAsync(string condition, string what)
        {
            for (var end = DateTime.UtcNow.AddMinutes(2); ; await Task.Delay(100))
            {
                var r = await AskAsync("Runtime.evaluate", new() { ["expression"] = condition, ["returnByValue"] = true });
                if (r["result"]?["value"] is JsonValue v && v.GetValueKind() == JsonValueKind.True) return;
                Assert.True(DateTime.UtcNow < end, "Waited in vain for " + what);
            }
        }

        public Task TypeAsync(string text) => AskAsync("Input.insertText", new() { ["text"] = text });

        /// <summary>Ctrl+S, inside this page only.</summary>
        public async Task SaveAsync()
        {
            foreach (var type in new[] { "rawKeyDown", "keyUp" })
                await AskAsync("Input.dispatchKeyEvent", new() { ["type"] = type, ["modifiers"] = 2, ["key"] = "s", ["code"] = "KeyS", ["windowsVirtualKeyCode"] = 83 });
        }

        public void Dispose() => _socket.Dispose();
    }
}
