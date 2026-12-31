using MacSCP.Core;
using MacSCP.Core.Files;

namespace MacSCP.App.Models;

// New file, move to another folder, select by name, folder size, rights of a whole tree, bookmarks.
public sealed partial class MainModel
{
    public async Task NewFileAsync(PaneModel pane)
    {
        if (!pane.IsInFolder) return;
        var (source, path, folder) = (pane.Source!, pane.Path, pane.RealPath);
        if (_dialogs.AskText("New file", "Name", "", "Create", n => NameProblem(pane, n)) is not { } name) return;
        if (await RunAsync(pane, $"Cannot create \"{name}\"", async () => { await EnsureSameAsync(source, path, folder); await source.MakeFileAsync(source.Join(folder, name)); })) await ShowAsync(pane, path, name);
    }

    /// <summary>Moves to another folder on the same side, without a copy in between. Never replaces anything.</summary>
    public async Task MoveToAsync(PaneModel pane, IReadOnlyList<Row> rows)
    {
        rows = [.. rows.Where(r => !r.IsParent)];
        if (rows.Count == 0 || !pane.IsInFolder) return;
        var (source, path, folder) = (pane.Source!, pane.Path, pane.RealPath);
        var what = rows.Count == 1 ? $"\"{rows[0].Name}\"" : $"{rows.Count:N0} items";
        if (_dialogs.AskText($"Move {what}", pane.Side == Side.Local ? "To which folder of this PC" : "To which folder of the server", path, "Move", t => t.Trim().Length == 0 ? "" : null) is not { } typed) return;
        // The real folders are compared. On this PC they are not moved to, because Windows writes them as \\?\C:\ and takes that for another drive.
        string to = "", real = "", from = "";
        if (!await RunAsync(pane, $"Cannot move {what}", async () =>
        {
            var there = await pane.ResolveAsync(typed, path);
            (real, from) = (await source.RealFolderAsync(there), await source.RealFolderAsync(folder));
            to = pane.Side == Side.Local ? there : real;
            if (!await source.IsFolderAsync(to)) throw MacScpException.Local($"There is no folder {to}.");
        }) || real == from) return;

        var failed = new List<string>();
        foreach (var row in rows)
        {
            var original = source.Join(folder, row.Name);
            try
            {
                char slash = pane.Side == Side.Local ? '\\' : '/';
                if ((real.TrimEnd(slash) + slash).StartsWith(from.TrimEnd(slash) + slash + row.Name + slash, pane.Side == Side.Local ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw MacScpException.Local($"\"{row.Name}\" cannot be moved into itself.");
                await EnsureSameAsync(source, path, folder);
                await source.RenameAsync(original, source.Join(to, row.Name));
            }
            catch (MacScpException e)
            {
                failed.Add(e.Message);
                if (e.Kind is ErrorKind.Ssh or ErrorKind.NotConnected) { pane.Report(e); break; }
            }
        }
        ShowProblems("moved", failed);
        if (pane.Path == path && !(pane == Remote && IsLost)) await pane.RefreshAsync();
    }

    private void ShowProblems(string done, IReadOnlyList<string> failed)
    {
        if (failed.Count > 0) _dialogs.Error(failed.Count == 1 ? $"Not everything was {done}" : $"{failed.Count:N0} items were not {done}", string.Join("\n", failed.Take(8)) + (failed.Count > 8 ? "\n..." : ""));
    }

    /// <summary>Adds files to the selection by name, or takes them out of it.</summary>
    public void SelectByName(PaneModel pane, bool add)
    {
        if (!pane.HasSource) return;
        if (_dialogs.AskText(add ? "Select by name" : "Deselect by name", "Names, for example *.txt; *.csv. A slash at the end is for folders: old*/", "*.*", add ? "Select" : "Deselect",
                             t => new NamePattern(t).IsEmpty ? "" : null) is not { } typed) return;
        var pattern = new NamePattern(typed);
        var names = pane.Selected.Select(r => r.Name).ToHashSet();
        foreach (var row in pane.Rows.Where(r => !r.IsParent && pattern.Matches(r.Entry))) if (add) names.Add(row.Name); else names.Remove(row.Name);
        pane.Mark(names);
    }

    public static void InvertSelection(PaneModel pane)
    {
        var names = pane.Selected.Select(r => r.Name).ToHashSet();
        pane.Mark([.. pane.Rows.Where(r => !r.IsParent && !names.Contains(r.Name)).Select(r => r.Name)]);
    }

    /// <summary>What the properties say about the size of folders, once the user wants to know.</summary>
    private static Func<Action<string>, CancellationToken, Task>? Measurer(IFileSource source, string folder, IReadOnlyList<Row> rows) => !rows.Any(r => r.Entry.IsDirectory) ? null : async (show, ct) =>
    {
        int own = rows.Count == 1 ? 1 : 0;   // What is inside one folder does not count that folder.
        string Text(TreeSize s) => $"{Format.Size(s.Bytes)} in {Format.Count(s.Files, "file")} and {Format.Count(s.Folders - own, "folder")}" + (s.Unread > 0 ? $", without {Format.Count(s.Unread, "folder")} that could not be read" : "");
        long shown = 0;
        var progress = new Progress<TreeSize>(s => { if (!ct.IsCancellationRequested && Volatile.Read(ref shown) >= 0 && Environment.TickCount64 - shown > 200) { shown = Environment.TickCount64; show(Text(s) + " so far"); } });
        try
        {
            var size = await FileTree.MeasureAsync(source, folder, rows.Select(r => r.Entry), progress, ct);
            shown = -1;   // A late report must not replace the result.
            show(Text(size));
        }
        catch (OperationCanceledException) { }
        catch (MacScpException e) { shown = -1; show(e.Message); }
    };

    public Bookmarks Bookmarks => field ??= new(System.IO.Path.Combine(Profile.Folder, "bookmarks.json"));
    private string? PlaceOf(PaneModel pane) => pane.Side == Side.Local ? Bookmarks.ThisPC : Site is { } site ? Bookmarks.Place(site) : null;
    public IReadOnlyList<string> BookmarksOf(PaneModel pane) => PlaceOf(pane) is { } place ? Bookmarks.For(place) : [];

    /// <summary>Remembers the folder on screen, or forgets it.</summary>
    public void ToggleBookmark(PaneModel pane)
    {
        if (!pane.IsInFolder || PlaceOf(pane) is not { } place) return;
        try { Bookmarks.Toggle(place, pane.Path); }
        catch (System.IO.IOException e) { _dialogs.Error("The bookmarks were not saved", e.Message); }
    }
}
