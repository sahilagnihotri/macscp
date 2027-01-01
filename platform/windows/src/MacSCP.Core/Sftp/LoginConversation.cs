using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Tmds.Ssh;

namespace MacSCP.Core.Sftp;

/// <summary>Answers a server during one login: from what is known where that is enough, otherwise by asking the user.</summary>
/// <param name="password">Null for a login with a key.</param>
/// <param name="isRepeated">See <see cref="LoginQuestion.IsRepeated"/>.</param>
/// <param name="isFurther">See <see cref="LoginQuestion.IsFurther"/>.</param>
/// <param name="waiting">Told when the user is being asked, and when that is over.</param>
internal sealed class LoginConversation(ConnectionSettings settings, string? password, bool isRepeated, Action<bool> waiting, bool isFurther = false) : ILoggerFactory, ILogger
{
    private const int MaxAttempts = 3, MaxQuestions = 10, MaxTexts = 10;
    // A hidden question with one of these words is not for the password, even when it says "one-time password".
    private static readonly string[] NotThePassword =
        ["code", "one-time", "one time", "onetime", "token", "verif", "factor", "authenticator", "challenge", "response", "new ", "einmal", "option"];
    private static readonly Regex Short = new(@"\b(otp|totp|hotp|2fa|mfa|pin|duo)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Page = new(@"\bhttps?://\S", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private bool _saidInDialog, _saidAsPassword;
    private int _questions, _texts;
    private long? _toldAt;
    private string _heard = "";

    /// <summary>Asked the user, so nobody else can log in with the same answers.</summary>
    public bool Asked { get; private set; }
    /// <summary>The user was asked for a password too, so the known one may be wrong.</summary>
    public bool AskedPassword { get; private set; }
    public bool Cancelled { get; private set; }
    /// <summary>The server wanted an answer, and there is nobody to ask.</summary>
    public bool Unanswered { get; private set; }
    /// <summary>The user was shown the address of a page, and the login then took as long as somebody needs there. So nobody else can log in without them either.</summary>
    public bool NeededPage => _toldAt is { } at && Stopwatch.GetElapsedTime(at) > TimeSpan.FromSeconds(3);
    /// <summary>The server accepted one step, for example the key, and wants another.</summary>
    public bool Partial { get; private set; }

    internal static bool IsPassword(LoginPrompt p) => p.IsSecret && !NotThePassword.Any(w => p.Text.Contains(w, StringComparison.OrdinalIgnoreCase)) && !Short.IsMatch(p.Text);

    /// <returns>Null gives up, and the library goes on with the next kind of login.</returns>
    public async ValueTask<IReadOnlyList<string>?> AnswerAsync(string title, string instruction, IReadOnlyList<LoginPrompt> prompts, int attempt, CancellationToken ct)
    {
        // A key that was refused is not replaced by a password that nobody chose to use.
        if (password is null && !Partial) return null;
        // A refused password alone is asked for by the app itself, which can also save it.
        if (attempt > MaxAttempts || attempt > 1 && !Asked) return null;
        if (prompts.Count == 0)   // Only something to read. It goes with the next question.
        {
            if (_heard.Length < 4000) _heard = $"{_heard}\n{title}\n{instruction}".Trim();
            Hear($"{title}\n{instruction}", mayWait: true);
            return [];
        }
        var answers = new string?[prompts.Count];
        if (!string.IsNullOrEmpty(password) && !_saidInDialog && prompts.ToList().FindIndex(IsPassword) is >= 0 and var i) (answers[i], _saidInDialog) = (password, true);
        var open = Enumerable.Range(0, answers.Length).Where(n => answers[n] is null).ToList();
        if (open.Count > 0)
        {
            var typed = await AskAsync(title, instruction, [.. open.Select(n => prompts[n])], attempt > 1, ct).ConfigureAwait(false);
            if (typed is null) return null;
            foreach (var (n, answer) in open.Zip(typed)) answers[n] = answer;
        }
        return answers!;
    }

    /// <summary>Passes on what the server says without a question. The server may wait for the user after it, so there is more time then, but not without end.</summary>
    /// <param name="mayWait">False when many servers send such a text to everybody and do not wait. Then only the address of a page gives more time.</param>
    public void Hear(string text, bool mayWait)
    {
        text = LoginQuestion.Clean(text, 1000, 12);
        if (text.Length == 0 || ++_texts > MaxTexts || settings.ServerSays?.Invoke(text) != true) return;
        bool page = Page.IsMatch(text);
        if (page) _toldAt = Stopwatch.GetTimestamp();
        if (page || mayWait) waiting(false);
    }

    /// <summary>For the servers that take a password without a conversation.</summary>
    public async ValueTask<string?> PasswordAsync(int attempt, CancellationToken ct)
    {
        if (!Partial && (password is null || Asked)) return null;
        if (!string.IsNullOrEmpty(password) && !_saidAsPassword) { _saidAsPassword = true; return password; }
        if (!Partial || attempt > MaxAttempts) return null;
        return (await AskAsync("", "", [new("Password", true)], attempt > 1, ct).ConfigureAwait(false))?[0];
    }

    private async Task<IReadOnlyList<string>?> AskAsync(string title, string instruction, IReadOnlyList<LoginPrompt> prompts, bool refused, CancellationToken ct)
    {
        if (settings.LoginPrompter is not { } prompter) { Unanswered = true; return null; }
        if (++_questions > MaxQuestions) return null;
        Asked = true;
        AskedPassword |= prompts.Any(IsPassword);
        // OpenSSH puts what the server has to say in front of the question, in the same text. The question is the last line.
        var parts = prompts.Select(p => p.Text.Trim()).Select(t => t.LastIndexOf('\n') is >= 0 and var end ? (t[..end], t[(end + 1)..]) : ("", t)).ToList();
        var question = new LoginQuestion(settings.Port == 22 ? settings.Host : $"{settings.Host}:{settings.Port}", LoginQuestion.Clean(title, 100), LoginQuestion.Clean(string.Join('\n', [_heard, instruction, .. parts.Select(p => p.Item1)]), 1000, 12),
            [.. prompts.Zip(parts, (p, t) => p with { Text = LoginQuestion.Clean(t.Item2, 200) })], refused, isRepeated) { IsFurther = isFurther };
        _heard = "";
        waiting(true);
        var answers = await prompter.AnswerAsync(question, ct).ConfigureAwait(false);
        waiting(false);
        if (answers is null) { Cancelled = true; throw new OperationCanceledException(); }   // Ends the login at once. Other kinds of login are not tried.
        return answers.Count == prompts.Count ? answers : null;
    }

    // ---- The library says only in its log that a step was accepted. Nothing else of the log is read, and nothing is kept.

    ILogger ILoggerFactory.CreateLogger(string category) => this;
    void ILoggerFactory.AddProvider(ILoggerProvider provider) { }
    void IDisposable.Dispose() { }
    IDisposable? ILogger.BeginScope<T>(T state) => null;
    bool ILogger.IsEnabled(LogLevel level) => level == LogLevel.Information;
    void ILogger.Log<T>(LogLevel level, EventId id, T state, Exception? e, Func<T, Exception?, string> text) { if (id.Name == "PartialSuccessAuth") Partial = true; }
}
