using MacSCP.Core.Files;

namespace MacSCP.App.Models;

/// <summary>File commands that came after the first ones. The rest is in MainModel.cs.</summary>
public sealed partial class MainModel
{
    /// <summary>Files dropped from Explorer on the side of this PC. Windows copies them, with its own questions and progress.</summary>
    /// <param name="folder">Null means the folder on screen.</param>
    /// <param name="window">Whose questions they are.</param>
    public async Task CopyHereAsync(IReadOnlyCollection<string> paths, string? folder = null, nint window = 0)
    {
        if (!Local.IsInFolder || !IsListed(Local, folder, out _)) return;
        var path = Local.Path;
        try { await Shell.ShellOperation.CopyAsync(paths, folder ?? path, window); }
        catch (System.IO.IOException e) { _dialogs.Error("Not everything was copied", e.Message); }
        if (Local.Path == path) await Local.RefreshAsync();   // Also when it was stopped: some may have arrived.
    }
}
