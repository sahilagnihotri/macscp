using System.Diagnostics;
using System.IO;
using MacSCP.Core.Editing;

namespace MacSCP.App.Models;

public sealed partial class MainModel
{
    internal Action<string> ShowFolder { get; set; } = folder =>
    {
        // Explorer gets a folder and nothing else, so nothing in it can be started by this.
        if (!Directory.Exists(folder)) throw new IOException($"{folder} is gone.");
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), [folder]));
    };

    /// <summary>At the start: copies for an editor that an earlier run left behind. Asks once about those that may hold changes.</summary>
    public async Task AskAboutLeftoversAsync()
    {
        using var model = new LeftoversModel(await Task.Run(new EditFolder(Profile.EditRoot).FindLeftovers), _remover, ShowFolder);
        if (model.Rows.Count > 0 && _dialogs.Leftovers(model)) model.KeepRest();
    }
}
