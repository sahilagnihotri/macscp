using System.IO;
using MacSCP.Core.Sites;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Models;

public sealed partial class MainModel
{
    private KeptTransfers? _kept;

    /// <summary>
    /// What was not finished at the end of an earlier connection to this server comes back into the list, paused. The user decides about each.
    /// </summary>
    private async Task KeepTransfersAsync(Site site, TransferQueue queue)
    {
        // The copies of edited files have a life of their own, see LeftoversModel.
        var edits = Path.TrimEndingDirectorySeparator(Profile.EditRoot) + Path.DirectorySeparatorChar;
        var kept = _kept = new(Path.Combine(Profile.Folder, "transfers"), new(site.Host, site.Port, site.Username), queue, r => !r.LocalPath.StartsWith(edits, StringComparison.OrdinalIgnoreCase));
        if (await kept.Taken is { Count: > 0 } damaged)
            _dialogs.Error("Some unfinished transfers are lost", $"The list of an earlier run cannot be read. Part files are still there, and starting the same transfer again continues from there. The damaged list is now here:\n{string.Join("\n", damaged)}");
    }

    /// <summary>What happens to transfers that stop now.</summary>
    private static string AfterLeaving(IEnumerable<MainModel> sessions) => "They stop now. What has arrived so far is kept, and " + (sessions.Any(s => s._kept is { IsWorking: false })
        ? "starting the same transfer again continues from there."
        : "after the next login to the same server they are in the list again, paused.");
}
