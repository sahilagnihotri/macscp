using System.Runtime.InteropServices;
using MacSCP.Core;
using MacSCP.Core.Files;

namespace MacSCP.App.Models;

public enum Side { Local, Remote }
public enum SortColumn { Name, Extension, Modified, Size, Rights }

/// <summary>One line in a pane. The first line of most folders is "..", which leads up.</summary>
public sealed class Row(FileEntry entry, bool isParent = false)
{
    public FileEntry Entry { get; } = entry;
    public bool IsParent { get; } = isParent;
    public string Name => Entry.Name;
    public bool IsLink => Entry.Kind == FileKind.Symlink;
    public string Size => Entry.Kind == FileKind.File ? Format.Size(Entry.Size) : "";
    public string Modified => IsParent ? "" : Format.Time(Entry.Modified);
    public string Rights => IsParent || Entry.Permissions == 0 ? "" : Format.Rights(Entry.Permissions);
    public string Extension => Entry.IsDirectory ? "" : System.IO.Path.GetExtension(Name);
    public bool IsHidden => !IsParent && Entry.IsHidden;
    public override string ToString() => Name;   // What screen readers say.
}

/// <summary>What one side shows: a folder of this PC or of the server. Used on the UI thread only.</summary>
public sealed partial class PaneModel(Side side) : Observable
{
    private readonly List<string> _back = [], _forward = [];
    private IReadOnlyList<FileEntry> _entries = [];
    private CancellationTokenSource? _loading;
    private int _unsafeNames;
    private bool _loaded;

    public Side Side { get; } = side;
    public IFileSource? Source { get; private set; }
    public string Title { get; private set => Set(ref field, value); } = side == Side.Local ? "This PC" : "Not connected";
    public string Path { get; private set { if (Set(ref field, value)) Raise(nameof(PathText)); } } = "";
    /// <summary>Where the rows were read, without links on the way. The same as Path on this PC.</summary>
    public string RealPath { get; private set; } = "";
    /// <summary>What transfers compare the folder with when they start. Null when it cannot be told, as for the list of drives.</summary>
    public string? ListedFolder { get; private set; }
    /// <summary>The same for the folder that ".." leads to.</summary>
    public string? ListedParent { get; private set; }
    /// <summary>The path as shown and typed. The list of drives has no path of its own.</summary>
    public string PathText => Side == Side.Local && _loaded && Path == LocalSource.Drives ? "Drives" : Path;
    public IReadOnlyList<Row> Rows { get; private set => Set(ref field, value); } = [];
    public string? Error { get; set => Set(ref field, value); }
    public bool IsBusy { get; private set => Set(ref field, value); }
    public bool IsActive { get; set => Set(ref field, value); }
    public bool HasSource => Source is not null;
    public string Status { get; private set => Set(ref field, value); } = "";
    public string? HiddenNote { get; private set => Set(ref field, value); }
    public SortColumn SortBy { get; private set => Set(ref field, value); }
    public bool Descending { get; private set => Set(ref field, value); }
    public bool ShowHidden { get; set { if (Set(ref field, value)) ShowAgain(); } } = true;

    /// <summary>The rows the user has selected, without "..". Set by the view.</summary>
    public IReadOnlyList<Row> Selected { get; private set; } = [];
    /// <summary>Asks the view to select these names. The cursor goes to the first, or with true stays where it was.</summary>
    public event Action<IReadOnlyCollection<string>, bool>? SelectRequested;
    /// <summary>The connection failed while listing.</summary>
    public event Action<MacScpException>? ConnectionLost;

    public bool CanGoBack => _back.Count > 0;
    public bool CanGoForward => _forward.Count > 0;
    /// <summary>False in the list of drives, where nothing can be created, deleted or copied.</summary>
    public bool IsInFolder => Source is not null && !(Side == Side.Local && Path == LocalSource.Drives);

    public void Select(IEnumerable<Row> rows) { Selected = [.. rows.Where(r => !r.IsParent)]; ShowStatus(); }

    /// <summary>Selects rows by name. The cursor stays where it is.</summary>
    public void Mark(IReadOnlyCollection<string> names) => SelectRequested?.Invoke(names, true);

    public void Attach(IFileSource? source)
    {
        _loading?.Cancel();
        (_loading, IsBusy) = (null, false);   // An answer that is already on its way belongs to the old source.
        _back.Clear(); _forward.Clear();
        (Source, _entries, _unsafeNames, _loaded, Error, Selected) = (source, [], 0, false, null, []);
        Title = source?.DisplayName ?? "Not connected";
        Path = "";
        Raise(nameof(HasSource));
        Show();
    }

    // ---- going places

    /// <summary>Lists a folder. On failure the pane stays where it is and says why.</summary>
    public Task<bool> GoAsync(string path, params string[] select) => LoadAsync(path, true, select);

    /// <summary>Lists the folder again. Without names, what is selected when the new list arrives stays selected.</summary>
    public Task<bool> RefreshAsync(params string[] select) => LoadAsync(Path, false, select.Length > 0 ? select : null);

    public Task<bool> UpAsync()
    {
        if (Source is null || Source.Parent(Path) is var parent && parent == Path || !IsInFolder) return Task.FromResult(false);
        return GoAsync(parent, Source.LastComponent(Path));
    }

    public async Task<bool> HomeAsync()
    {
        if (Source is null) return false;
        try { return await GoAsync(await Source.HomeDirectoryAsync()); }
        catch (MacScpException e) { Report(e); return false; }
    }

    public Task<bool> RootAsync() => GoAsync(Side == Side.Remote ? "/" : System.IO.Path.GetPathRoot(Path) is { Length: > 0 } root ? root : LocalSource.Drives);
    public Task<bool> BackAsync() => StepAsync(_back, _forward);
    public Task<bool> ForwardAsync() => StepAsync(_forward, _back);

    private async Task<bool> StepAsync(List<string> from, List<string> to)
    {
        if (from.Count == 0) return false;
        var (target, here) = (from[^1], Path);
        if (!await LoadAsync(target, false, [])) return false;
        from.RemoveAt(from.Count - 1);
        to.Add(here);
        Raise(nameof(CanGoBack)); Raise(nameof(CanGoForward));
        return true;
    }

    /// <summary>Goes where the user typed.</summary>
    public async Task<bool> GoToTypedAsync(string text)
    {
        try { return await GoAsync(await ResolveAsync(text, Path)); }
        catch (MacScpException e) { Report(e); return false; }
    }

    /// <summary>The folder the user means: "~", a relative path, "%TEMP%" or "Drives" work too. Nothing means the home folder on a server, and the drives here.</summary>
    /// <param name="from">Where a relative path begins.</param>
    public async Task<string> ResolveAsync(string text, string from)
    {
        text = text.Trim();
        if (Source is not RemoteSource remote)
        {
            if (text.Length == 0 || text.Equals("Drives", StringComparison.OrdinalIgnoreCase)) return LocalSource.Drives;
            text = Environment.ExpandEnvironmentVariables(text.Trim('"'));
            if (text == "~" || text.StartsWith(@"~\") || text.StartsWith("~/")) text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + text[1..];
            try { return System.IO.Path.GetFullPath(text.Length == 2 && text[1] == ':' ? text + @"\" : text, from == LocalSource.Drives ? @"C:\" : from); }
            catch (Exception e) when (e is ArgumentException or System.IO.IOException or NotSupportedException) { throw MacScpException.Local($"\"{text}\" is not a path."); }
        }
        if (text.Length == 0) return await remote.HomeDirectoryAsync();
        if (text == "~" || text.StartsWith("~/")) text = PosixPath.Join(await remote.HomeDirectoryAsync(), text.Length > 2 ? text[2..] : ".");
        return await remote.Session.RealPathAsync(text.StartsWith('/') ? text : PosixPath.Join(from, text));
    }

    /// <summary>Opens a folder, or a link that leads to one. False when the row is a file.</summary>
    public async Task<bool> OpenAsync(Row row)
    {
        if (Source is null) return true;
        if (row.IsParent) { await UpAsync(); return true; }
        var path = Source.Join(Path, row.Name);
        try { if (!row.Entry.IsDirectory && !(row.IsLink && await Source.IsFolderAsync(path))) return false; }
        catch (MacScpException e) { Report(e); return true; }
        await GoAsync(path);
        return true;
    }

    private async Task<bool> LoadAsync(string path, bool remember, string[]? select)
    {
        if (Source is not { } source) return false;
        _loading?.Cancel();
        var mine = _loading = new();
        IsBusy = true;
        try
        {
            // On a server the list is read from where the folder really is, and commands work there too, so a link put in its place later is not followed.
            var real = source is RemoteSource ? await source.RealFolderAsync(path, mine.Token) : path;
            var parent = source.Parent(path);
            // Without a link on the way the folder above is known. Only then can the question to the server be saved.
            var listed = source is RemoteSource ? real : await WhereAsync(path);
            var above = source is RemoteSource && real == path ? parent : await WhereAsync(parent);
            async Task<string?> WhereAsync(string folder)
            {
                // Some drives cannot tell. Then the transfer looks for itself when it starts.
                try { return folder == LocalSource.Drives ? null : await source.RealFolderAsync(folder, mine.Token); }
                catch (MacScpException e) when (e.Kind is not (ErrorKind.Ssh or ErrorKind.NotConnected or ErrorKind.ConnectionFailed)) { return null; }
            }
            var (entries, hidden) = await source.ListCountingAsync(real, mine.Token);
            if (_loading != mine) return false;   // The user went somewhere else meanwhile.
            if (remember && _loaded && path != Path)
            {
                _back.Add(Path); _forward.Clear();
                Raise(nameof(CanGoBack)); Raise(nameof(CanGoForward));
            }
            bool drives = !_loaded;
            (_entries, _unsafeNames, _loaded, Error) = (entries, hidden, true, null);
            (Path, RealPath, ListedFolder, ListedParent) = (path, real, listed, above);
            if (drives) Raise(nameof(PathText));
            var names = select ?? [.. Selected.Select(r => r.Name)];
            Selected = [];
            Show();
            SelectRequested?.Invoke(names, select is null);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (MacScpException e) { if (_loading == mine) Report(e); return false; }
        finally { if (_loading == mine) { IsBusy = false; _loading = null; } mine.Dispose(); }
    }

    public void Report(MacScpException e)
    {
        Error = e.Message;
        if (Side == Side.Remote && e.Kind is ErrorKind.Ssh or ErrorKind.NotConnected or ErrorKind.ConnectionFailed) ConnectionLost?.Invoke(e);
    }

    // ---- what is shown

    public void Sort(SortColumn column)
    {
        if (SortBy == column) Descending = !Descending;
        // New dates and large files are what people look for, so those start at the top.
        else (SortBy, Descending) = (column, column is SortColumn.Modified or SortColumn.Size);
        ShowAgain();
    }

    private void ShowAgain()
    {
        var names = Selected.Select(r => r.Name).ToList();
        Selected = [];
        Show();
        SelectRequested?.Invoke(names, true);
    }

    private void Show()
    {
        var visible = _entries.Where(e => ShowHidden || !e.IsHidden).ToList();
        visible.Sort(Compare);
        var rows = visible.ConvertAll(e => new Row(e));
        if (_loaded && Source is not null && IsInFolder && Source.Parent(Path) != Path) rows.Insert(0, new(new("..", FileKind.Directory, 0, default), true));
        Rows = rows;
        int unseen = _entries.Count - visible.Count;
        HiddenNote = _unsafeNames > 0 ? $"{Format.Count(_unsafeNames, "entry", "entries")} not shown: the name contains a line break"
                   : unseen > 0 ? $"{unseen:N0} hidden" : null;
        ShowStatus();
    }

    private void ShowStatus()
    {
        if (!_loaded) { Status = ""; return; }
        if (Selected.Count > 0) { Status = $"{Selected.Count:N0} of {Rows.Count(r => !r.IsParent):N0} selected, {Format.Size(Selected.Sum(r => r.Entry.Size))}"; return; }
        var entries = Rows.Where(r => !r.IsParent).ToList();
        int folders = entries.Count(r => r.Entry.IsDirectory);
        Status = !IsInFolder ? Format.Count(entries.Count, "drive")
               : $"{Format.Count(entries.Count - folders, "file")}, {Format.Count(folders, "folder")}, {Format.Size(entries.Where(r => r.Entry.Kind == FileKind.File).Sum(r => r.Entry.Size))}";
    }

    private int Compare(FileEntry a, FileEntry b)
    {
        if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;   // Folders first, whichever way the list is sorted.
        int c = SortBy switch
        {
            SortColumn.Size => a.Size.CompareTo(b.Size),
            SortColumn.Modified => a.Modified.CompareTo(b.Modified),
            SortColumn.Rights => a.Permissions.CompareTo(b.Permissions),
            SortColumn.Extension => StringComparer.CurrentCultureIgnoreCase.Compare(System.IO.Path.GetExtension(a.Name), System.IO.Path.GetExtension(b.Name)),
            _ => 0,
        };
        if (c != 0) return Descending ? -c : c;
        c = StrCmpLogicalW(a.Name, b.Name);
        if (c == 0) c = string.CompareOrdinal(a.Name, b.Name);
        return Descending && SortBy == SortColumn.Name ? -c : c;
    }

    // "file9" before "file10", the order Explorer uses.
    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int StrCmpLogicalW(string a, string b);
}
