using MacSCP.Core.Files;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Models;

public sealed partial class MainModel
{
    /// <summary>
    /// Files of the server for a program that they are dragged to. Such a program names no folder, so the queue cannot do it:
    /// it fetches them itself, through a session of their own.
    /// </summary>
    public OfferedFiles? Offer(IReadOnlyList<Row> rows)
    {
        if (_opener is not { } opener || Remote.Source is not RemoteSource source || !Remote.IsInFolder) return null;
        var ui = SynchronizationContext.Current!;
        return new(opener.OpenAsync, Remote.Path, rows.Where(r => !r.IsParent).Select(r => r.Entry), text => ui.Post(_ => { if (Remote.Source == source) Remote.Error = text; }, null));
    }
}
