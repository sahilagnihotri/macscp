using System.Globalization;
using System.Text;

namespace MacSCP.Core.Sftp;

/// <param name="Text">Written by the server.</param>
/// <param name="IsSecret">The answer must not be shown while it is typed.</param>
public sealed record LoginPrompt(string Text, bool IsSecret);

/// <summary>What a server wants to know besides the password, such as a one time code.</summary>
/// <param name="Title">Written by the server, like the instruction and the prompts, so it may be a lie. Often empty.</param>
/// <param name="IsRefused">The server did not accept the answers before.</param>
/// <param name="IsRepeated">The user was logged in, and the connection broke.</param>
public sealed record LoginQuestion(string Server, string Title, string Instruction, IReadOnlyList<LoginPrompt> Prompts, bool IsRefused, bool IsRepeated)
{
    /// <summary>The user is logged in, but the server allows one session for each login, and that one is in use.</summary>
    public bool IsFurther { get; init; }

    /// <summary>Text of a server for a dialog: without characters that hide or turn around what is shown, and not longer than a dialog can hold.</summary>
    internal static string Clean(string text, int longest, int lines = 1)
    {
        var clean = new StringBuilder();
        int breaks = 0;
        foreach (var rune in text.Trim().EnumerateRunes())
        {
            if (clean.Length >= longest) { clean.Append("..."); break; }
            if (rune.Value == '\n' && ++breaks < lines) { clean.Append('\n'); continue; }
            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned: break;
                case UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator: clean.Append(' '); break;
                default: clean.Append(rune.ToString()); break;
            }
        }
        return clean.ToString().Trim();
    }
}

/// <summary>Asked for whatever a saved password or key cannot answer. The answers are used once and never kept.</summary>
public interface ILoginPrompter
{
    /// <returns>One answer for each prompt, or null when the user would rather not log in.</returns>
    Task<IReadOnlyList<string>?> AnswerAsync(LoginQuestion question, CancellationToken ct);
}
