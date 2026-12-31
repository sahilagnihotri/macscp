using MacSCP.Core.Sftp;

namespace MacSCP.App.Tests;

internal sealed partial class FakeDialogs
{
    public Func<LoginQuestion, IReadOnlyList<string>?> OnLogin = q => throw new InvalidOperationException("Unexpected question of the server: " + q.Prompts[0].Text);
    public Task<IReadOnlyList<string>?> AnswerAsync(LoginQuestion question, CancellationToken ct) => Task.FromResult(OnLogin(question));
}
