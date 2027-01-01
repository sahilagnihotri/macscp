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
        List<string> gone = [];
        if (kept.Expired > 0) gone.Add($"{Format.Count(kept.Expired, "transfer")} waited for more than 30 days.");
        if (kept.LeftOut > 0) gone.Add($"{Format.Count(kept.LeftOut, "transfer")} did not fit, because the list keeps {KeptTransfers.Limit:N0} at most.");
        if (gone.Count > 0) _dialogs.Error("Some unfinished transfers are no longer in the list", $"{string.Join("\n", gone)}\n\nNo file was deleted. Starting the same transfer again continues from where it stopped.");
    }

    /// <summary>The list of unfinished transfers could not be written when the connection was closed, and the user does not know yet.</summary>
    private bool _listIsLost;
    /// <summary>The window is going away and tells it itself, when it has waited for everything.</summary>
    internal bool IsQuitting { get; set; }

    internal static void TellLostLists(IEnumerable<MainModel> sessions, IDialogs dialogs)
    {
        var lost = sessions.Where(s => s._listIsLost).ToList();
        if (lost.Count == 0) return;
        foreach (var s in lost) s._listIsLost = false;
        dialogs.Error("The list of unfinished transfers was not saved", "After the next login it can be missing or out of date. What has arrived so far is kept, and starting the same transfer again continues from there.\n\n"
            + $"Look whether the disk is full, and whether MacSCP may write to this folder:\n{Path.Combine(lost[0].Profile.Folder, "transfers")}");
    }

    /// <summary>What happens to transfers that stop now.</summary>
    private static string AfterLeaving(IEnumerable<MainModel> sessions) => "They stop now. What has arrived so far is kept, and " + (sessions.Any(s => s._kept is { IsWorking: false })
        ? "starting the same transfer again continues from there."
        : sessions.Any(s => s._kept is { TooMany: > 0 }) ? $"after the next login to the same server the first {KeptTransfers.Limit:N0} are in the list again, paused. Starting the others again continues from there."
        : "after the next login to the same server they are in the list again, paused.");
}
