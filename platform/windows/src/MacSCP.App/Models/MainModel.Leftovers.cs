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
        using var model = new LeftoversModel(await Task.Run(() => new EditFolder(Profile.EditRoot).FindLeftovers()), _remover, ShowFolder);
        if (model.Rows.Count > 0 && _dialogs.Leftovers(model)) model.KeepRest();
    }

    /// <summary>After a login: the copies that came from this very server and user can be sent now.</summary>
    public async Task OfferLeftoversAsync()
    {
        if (_settings is not { } settings || Transfers.Queue is not { } queue) return;
        var server = new EditOrigin(settings.Host, settings.Port, settings.Username);
        using var model = new LeftoversModel(await Task.Run(() => new EditFolder(Profile.EditRoot).FindLeftovers(server)), _remover, ShowFolder, canSend: true);
        if (model.Rows.Count == 0 || Transfers.Queue != queue || !_dialogs.Leftovers(model)) return;
        model.KeepRest();
        // Another server may be connected by now. Then the copies stay, and the next login asks again.
        if (Transfers.Queue == queue) foreach (var copy in model.TakeToSend()) Edits.Send(copy);
    }
}
