using System.Collections.Concurrent;
using System.Windows.Threading;
using MacSCP.App.Models;
using MacSCP.Core.Editing;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;
using MacSCP.Core.Sites;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

/// <summary>One UI thread with the real app resources. WPF allows one Application per process.</summary>
internal static class Ui
{
    private static int _running;
    private static volatile Exception? _unhandled;

    private static readonly Lazy<Dispatcher> Thread = new(() =>
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var t = new System.Threading.Thread(() =>
        {
            var app = new App { OnlyResources = true };
            app.InitializeComponent();
            app.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;   // After App.xaml, which sets another.
            // An error that nobody waits for would end the process, and then no test is named.
            app.DispatcherUnhandledException += (_, e) => { if (Volatile.Read(ref _running) > 0) (_unhandled, e.Handled) = (e.Exception, true); };
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return ready.Task.Result;
    });

    /// <summary>Runs a whole test on the UI thread, awaits included. Fails when that thread is held up, or when an error there was lost, perhaps by another test that runs beside this one.</summary>
    public static async Task RunAsync(Func<Task> test)
    {
        if (Interlocked.Increment(ref _running) == 1) _unhandled = null;
        try
        {
            var run = Thread.Value.InvokeAsync(test).Task.Unwrap();
            while (await Task.WhenAny(run, Task.Delay(2000)).ConfigureAwait(false) != run)
            {
                var answer = Thread.Value.InvokeAsync(() => { }).Task;
                if (await Task.WhenAny(answer, run, Task.Delay(TimeSpan.FromSeconds(Patience))).ConfigureAwait(false) is var first && first != answer && first != run) Assert.Fail("The UI thread is held up.");
            }
            await run.ConfigureAwait(false);
            if (_unhandled is { } lost) Assert.Fail("An error on the UI thread was lost: " + lost);
        }
        finally { Interlocked.Decrement(ref _running); }
    }

    /// <summary>Seconds. Shorter in scripts/falsify.py, where most waits are in vain on purpose.</summary>
    public static readonly int Patience = int.TryParse(Environment.GetEnvironmentVariable("MACSCP_PATIENCE"), out var s) ? s : 240;

    /// <summary>The limit is only for a real hang. A PC that is busy with other work can need many times the usual time.</summary>
    public static async Task UntilAsync(Func<bool> done, string what, int seconds = 0)
    {
        for (var end = DateTime.UtcNow.AddSeconds(Math.Max(seconds, Patience)); !done(); await Task.Delay(20))
        {
            if (_unhandled is { } lost) Assert.Fail($"An error on the UI thread was lost while waiting for {what}: {lost}");
            if (DateTime.UtcNow > end) Assert.Fail("Waited in vain for: " + what);
        }
    }
}

/// <summary>Answers from a script and keeps what was asked. A question nobody expected fails the test.</summary>
internal sealed partial class FakeDialogs : IDialogs
{
    public ConcurrentQueue<string> Said { get; } = new();
    public Func<string, bool> OnConfirm = t => throw new InvalidOperationException("Unexpected question: " + t);
    public Func<Func<string, string?>, string?> OnText = _ => throw new InvalidOperationException("Unexpected question for a text");
    public Func<string?, (string, bool)?> OnSecret = r => throw new InvalidOperationException("Unexpected question for a password: " + r);
    public Func<FileProperties, Rights?> OnProperties = _ => null;
    public Func<ConflictInfo, ConflictDecision> OnConflict = i => throw new InvalidOperationException("Unexpected conflict: " + i.Name);
    public HostKeyDecision HostKey = HostKeyDecision.TrustOnce;
    public int HostKeysAsked;
    public List<string> Errors { get; } = [];

    public bool Confirm(string title, string text, string action, bool danger = false) { Said.Enqueue($"{title}|{text}|{action}|{danger}"); return OnConfirm(title); }
    public string? AskText(string title, string label, string initial, string action, Func<string, string?> problem) => OnText(problem);
    public (string Secret, bool Save)? AskSecret(Site site, string? reason, bool canSave) => OnSecret(reason);
    public Func<string, IReadOnlyList<Editor>, string?, bool, (string, bool)?> OnEditor = (f, _, _, _) => throw new InvalidOperationException("Unexpected question for an editor: " + f);
    public (string Program, bool Remember)? AskEditor(string file, IReadOnlyList<Editor> found, string? usual, bool remember) => OnEditor(file, found, usual, remember);
    public List<SyncModel> Synchronised { get; } = [];
    public void Synchronise(SyncModel model) => Synchronised.Add(model);
    public void Error(string title, string text) => Errors.Add($"{title}: {text}");
    public Rights? Properties(FileProperties properties) => OnProperties(properties);
    public Task<HostKeyDecision> DecideAsync(HostKeyInfo info, CancellationToken ct) { Interlocked.Increment(ref HostKeysAsked); return Task.FromResult(HostKey); }
    public Task<ConflictDecision> ResolveAsync(ConflictInfo info, CancellationToken ct) => Task.FromResult(OnConflict(info));
}

/// <summary>Deletes for real, but only inside the folder of the test.</summary>
internal sealed class OnlyInside(string folder) : ILocalRemover
{
    public List<string> Removed { get; } = [];
    private void Check(string path) { Assert.StartsWith(folder + "\\", Path.GetFullPath(path)); Removed.Add(path); }
    public void RemoveFile(string path) { Check(path); File.Delete(path); }
    public void RemoveTree(string path) { Check(path); Directory.Delete(path, true); }
}
