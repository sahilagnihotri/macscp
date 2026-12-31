using MacSCP.Core.Editing;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;
using MacSCP.Core.Sites;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Models;

/// <summary>Everything the app asks the user. Called on the UI thread, except the two core interfaces it includes.</summary>
public partial interface IDialogs : IHostKeyPrompter, IConflictResolver
{
    /// <param name="action">What the button says, for example "Delete".</param>
    bool Confirm(string title, string text, string action, bool danger = false);
    /// <param name="problem">Why a text cannot be used, or null when it can.</param>
    string? AskText(string title, string label, string initial, string action, Func<string, string?> problem);
    (string Secret, bool Save)? AskSecret(Site site, string? reason, bool canSave);
    /// <summary>Which program edits files. Null when the user would rather not.</summary>
    /// <param name="usual">What was remembered before.</param>
    /// <param name="remember">Whether the box to remember the answer is ticked at first.</param>
    (string Program, bool Remember)? AskEditor(string file, IReadOnlyList<Editor> found, string? usual, bool remember);
    /// <summary>Shows the window that compares and synchronises.</summary>
    void Synchronise(SyncModel model);
    void Error(string title, string text);
    /// <summary>Shows the properties and returns new permissions, or null when nothing should change.</summary>
    Rights? Properties(FileProperties properties);
}

/// <param name="Permissions">Null when they do not apply: on this PC, or for a link.</param>
public sealed record FileProperties(string Name, string Location, string Kind, string Size, string Modified, string? LinkTarget, int? Permissions)
{
    /// <summary>Adds up what is in the folders and tells how far it is. Null when there is no folder.</summary>
    public Func<Action<string>, CancellationToken, Task>? Measure { get; init; }
    /// <summary>There are folders whose contents can get new rights too.</summary>
    public bool HasInside { get; init; }
}

/// <summary>New rights.</summary>
/// <param name="Inside">Also for everything in the folders.</param>
public readonly record struct Rights(int Mode, bool Inside = false)
{
    public static implicit operator Rights(int mode) => new(mode);
}
