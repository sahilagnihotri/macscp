using MacSCP.Core.Files;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Models;

public sealed partial class MainModel
{
    // Weak, because only the program that takes the files knows how long it wants them.
    private readonly List<WeakReference<OfferedFiles>> _offered = [];
    internal IEnumerable<OfferedFiles> Offered => _offered.Select(o => o.TryGetTarget(out var files) ? files : null).OfType<OfferedFiles>();

    /// <summary>Another program is still copying files that were dragged to it.</summary>
    public bool IsCopyingOut => Offered.Any(o => o.IsInUse);

    /// <summary>No program gets anything any more from what was dragged out of this tab.</summary>
    private Task EndOffersAsync()
    {
        var all = Offered.ToList();
        _offered.Clear();
        return Task.WhenAll(all.Select(o => o.EndAsync()));
    }

    /// <summary>
    /// Files of the server for a program that they are dragged to. Such a program names no folder, so the queue cannot do it:
    /// it fetches them itself, through a session of their own.
    /// </summary>
    public OfferedFiles? Offer(IReadOnlyList<Row> rows)
    {
        if (_opener is not { } opener || Remote.Source is not RemoteSource source || !Remote.IsInFolder) return null;
        var ui = SynchronizationContext.Current!;
        var files = new OfferedFiles(opener.OpenForDragAsync, Remote.Path, rows.Where(r => !r.IsParent).Select(r => r.Entry), text => ui.Post(_ => { if (Remote.Source == source) Remote.Error = text; }, null))
        {
            // Explorer stays silent then, and someone who looks there would wait for files that never come.
            NothingCopied = reason => ui.Post(_ => { if (Remote.Source == source) _dialogs.Error("Nothing was copied to the other program", $"The folder on the server could not be read, so it got no files.\n\n{reason}"); }, null),
        };
        _offered.RemoveAll(o => !o.TryGetTarget(out _));
        _offered.Add(new(files));
        return files;
    }
}
