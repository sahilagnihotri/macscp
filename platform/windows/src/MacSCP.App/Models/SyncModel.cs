using MacSCP.Core;
using MacSCP.Core.Files;
using MacSCP.Core.Sync;

namespace MacSCP.App.Models;

public sealed class SyncRow(SyncItem item) : Observable
{
    public SyncItem Item { get; } = item;
    public bool CanTick => Item.Action != SyncAction.Nothing;
    public bool IsTicked { get; set { if (CanTick) Set(ref field, value); } } = item.Suggested;
    public string Path => Item.Path.Length == 0 ? "This folder" : Item.Path;
    public string Action => Item.Action switch
    {
        SyncAction.Upload => "Upload",
        SyncAction.Download => "Download",
        SyncAction.DeleteOnServer => "Delete on the server",
        SyncAction.DeleteHere => "Delete on this PC",
        _ => "Leave alone",
    };
    public bool IsDelete => Item.Action is SyncAction.DeleteHere or SyncAction.DeleteOnServer;
    public string Reason => char.ToUpper(Item.Reason[0]) + Item.Reason[1..];
    public string Here => Told(Item.Here);
    public string There => Told(Item.There);
    private static string Told(FileEntry? e) => e is null ? "" : e.Kind == FileKind.File ? $"{Format.Time(e.Modified)}, {Format.Size(e.Size)}" : e.IsDirectory ? "Folder" : "Link or special file";
    public override string ToString() => $"{Path}, {Action}, {Reason}" + (CanTick ? IsTicked ? ", ticked" : ", not ticked" : "");
}

/// <summary>Compares the two folders on screen and makes one like the other. Nothing changes before the user saw the list.</summary>
public sealed class SyncModel(MainModel main, IDialogs dialogs, LocalSource local, IFileSource remote) : Observable
{
    private CancellationTokenSource? _stop;

    public string LocalFolder { get; } = main.Local.Path;
    public string RemoteFolder { get; } = main.Remote.Path;
    public SyncDirection Direction { get; set { if (!Set(ref field, value)) return; if (value == SyncDirection.Both) Delete = false; Raise(nameof(CanDelete)); Outdate(); } }
    /// <summary>With both ways nobody can tell a new file from one that was deleted on the other side.</summary>
    public bool CanDelete => Direction != SyncDirection.Both;
    public bool Delete { get; set { if (Set(ref field, value && CanDelete)) Outdate(); } }
    public bool Subfolders { get; set { if (Set(ref field, value)) Outdate(); } } = true;
    public IReadOnlyList<SyncRow> Rows { get; private set => Set(ref field, value); } = [];
    public bool IsBusy { get; private set { if (Set(ref field, value)) Raise(nameof(CanRun)); } }
    /// <summary>The list belongs to these options.</summary>
    public bool IsCompared { get; private set => Set(ref field, value); }
    public string Status { get; private set => Set(ref field, value); } = "Nothing changes until you have seen the list.";
    public string? Problem { get; private set => Set(ref field, value); }
    public bool CanRun => IsCompared && !IsBusy && Rows.Any(r => r.IsTicked);
    public bool? AllTicked
    {
        get { var some = Rows.Where(r => r.CanTick).ToList(); return some.Count == 0 || !some.Exists(r => r.IsTicked) ? false : some.TrueForAll(r => r.IsTicked) ? true : null; }
        set { Tick(Rows, value == true); }
    }

    private void Outdate() { _stop?.Cancel(); (IsCompared, Rows, Problem, Status) = (false, [], null, "Nothing changes until you have seen the list."); }

    public void Tick(IEnumerable<SyncRow> rows, bool on) { _ticking = true; foreach (var r in rows) r.IsTicked = on; Count(); }

    public void Stop() => _stop?.Cancel();

    public async Task CompareAsync()
    {
        if (IsBusy) return;
        Outdate();
        using var mine = _stop = new();
        IsBusy = true;
        try
        {
            int seen = 0;
            var news = new Progress<string>(path => { if (IsBusy && _stop == mine) Status = $"Reading folder {++seen:N0}: {(path.Length == 0 ? RemoteFolder : path)}"; });
            var items = await FolderSync.CompareAsync(local, remote, LocalFolder, RemoteFolder, new(Direction, Delete, Subfolders), ((IProgress<string>)news).Report, mine.Token);
            mine.Token.ThrowIfCancellationRequested();
            (Rows, IsCompared) = ([.. items.Select(i => new SyncRow(i))], true);
            foreach (var r in Rows) r.PropertyChanged += (_, _) => { if (!_ticking) Count(); };
        }
        catch (OperationCanceledException) { Status = "The comparison was stopped."; }
        catch (MacScpException e) { (Problem, Status) = (e.Message, "The folders were not compared."); }
        finally { (_stop, IsBusy) = (null, false); }
        if (IsCompared) Count();
    }

    private bool _ticking;

    private void Count()
    {
        _ticking = false;
        if (!IsCompared) return;
        if (Rows.Count == 0) { Status = "Both folders hold the same. There is nothing to do."; Raise(nameof(CanRun)); Raise(nameof(AllTicked)); return; }
        var ticked = Rows.Where(r => r.IsTicked).ToList();
        int N(SyncAction a) => ticked.Count(r => r.Item.Action == a);
        var parts = new[] { (N(SyncAction.Upload), "to upload"), (N(SyncAction.Download), "to download"), (N(SyncAction.DeleteOnServer), "to delete on the server"), (N(SyncAction.DeleteHere), "to delete on this PC") }.Where(p => p.Item1 > 0).Select(p => $"{p.Item1:N0} {p.Item2}").ToList();
        Status = $"{Format.Count(Rows.Count, "difference")}. " + (parts.Count > 0 ? "Ticked: " + string.Join(", ", parts) + "." : "Nothing is ticked.");
        Raise(nameof(CanRun)); Raise(nameof(AllTicked));
    }

    /// <summary>Does what is ticked. False when nothing was started.</summary>
    public async Task<bool> RunAsync()
    {
        if (!CanRun || main.Transfers.Queue is not { } queue) return false;
        var ticked = Rows.Where(r => r.IsTicked).Select(r => r.Item).ToList();
        var deletes = ticked.Where(i => i.Action is SyncAction.DeleteHere or SyncAction.DeleteOnServer).ToList();
        using var mine = _stop = new();
        IsBusy = true;   // From here on, because the questions take time and the list must not change behind them.
        var failed = new List<string>();
        try
        {
            if (deletes.Count > 0)
            {
                // The same warning as for a plain delete. DEFER(M1-rmrf-race)
                bool shared = false;
                foreach (var folder in deletes.Where(i => i.Action == SyncAction.DeleteOnServer && i.IsDirectory).Select(i => i.RemoteFolder).Distinct()) shared = shared || await MainModel.IsSharedAsync(remote, folder);
                if (mine.IsCancellationRequested) return false;
                bool there = deletes.Exists(i => i.Action == SyncAction.DeleteOnServer), folders = deletes.Exists(i => i.IsDirectory);
                if (!dialogs.Confirm(deletes.Count == 1 ? $"Delete \"{deletes[0].Path}\"?" : $"Delete {deletes.Count:N0} items?",
                    (folders ? "Folders are deleted with everything in them. " : "") + (there ? $"They are deleted from {RemoteFolder} on the server, which has no recycle bin. This cannot be undone." : $"They go from {LocalFolder} to the Recycle Bin.") + (shared ? MainModel.SharedWarning : ""), "Delete and synchronise", danger: true)) return false;
            }
            if (main.Transfers.Queue != queue) return false;
            queue.Enqueue(FolderSync.Transfers(ticked));
            if (deletes.Count == 0) return true;
            for (int i = 0; i < deletes.Count; i++)
            {
                Status = $"Deleting {i + 1:N0} of {deletes.Count:N0}: {deletes[i].Path}";
                try { await FolderSync.DeleteAsync(deletes[i], local, remote, mine.Token); }
                catch (MacScpException e) { failed.Add(e.Message); if (e.Kind is ErrorKind.Ssh or ErrorKind.NotConnected) break; }
            }
        }
        catch (OperationCanceledException) { failed.Add("The rest was not deleted, because you stopped it. Copies that were started go on in the list of transfers."); }
        finally { (_stop, IsBusy) = (null, false); }
        if (failed.Count > 0) dialogs.Error("Not everything was deleted", string.Join("\n", failed.Take(8)) + (failed.Count > 8 ? $"\nand {failed.Count - 8:N0} more" : ""));
        if (!main.IsLost) await Task.WhenAll(main.Local.RefreshAsync(), main.Remote.RefreshAsync());
        return true;
    }
}
