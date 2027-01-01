using MacSCP.App.Models;
using MacSCP.Core;
using MacSCP.Core.Files;

namespace MacSCP.App.Tests;

public sealed class PaneTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("macscp-app-").FullName;
    private readonly PaneModel _pane = new(Side.Local);
    private IReadOnlyCollection<string> _asked = [];
    private bool _keep;

    public PaneTests()
    {
        foreach (var (name, size) in new[] { ("file10.txt", 5), ("file9.txt", 50), ("B.zip", 500), (".hidden", 1) }) File.WriteAllBytes(Path.Combine(_root, name), new byte[size]);
        Directory.CreateDirectory(Path.Combine(_root, "sub", "deep"));
        _pane.SelectRequested += (names, keep) => (_asked, _keep) = (names, keep);
        _pane.Attach(new LocalSource(new OnlyInside(_root), _root));
    }

    public void Dispose() => Directory.Delete(_root, true);
    private string Names => string.Join(' ', _pane.Rows.Select(r => r.Name));
    private Row Row(string name) => _pane.Rows.Single(r => r.Name == name);

    [Fact]
    public async Task Sorts_folders_first_and_numbers_by_value()
    {
        Assert.True(await _pane.GoAsync(_root));
        Assert.Equal(".. sub .hidden B.zip file9.txt file10.txt", Names);
        _pane.Sort(SortColumn.Name);
        Assert.Equal(".. sub file10.txt file9.txt B.zip .hidden", Names);
        _pane.Sort(SortColumn.Size);   // Large files first.
        Assert.Equal(".. sub B.zip file9.txt file10.txt .hidden", Names);
        _pane.Sort(SortColumn.Size);
        Assert.Equal(".. sub .hidden file10.txt file9.txt B.zip", Names);
        _pane.Sort(SortColumn.Extension);
        Assert.Equal(".. sub .hidden file9.txt file10.txt B.zip", Names);
        File.SetLastWriteTimeUtc(Path.Combine(_root, "file9.txt"), DateTime.UtcNow.AddYears(1));
        await _pane.RefreshAsync();
        _pane.Sort(SortColumn.Modified);
        Assert.Equal("file9.txt", _pane.Rows[2].Name);
    }

    [Fact]
    public async Task Status_and_hidden_files()
    {
        await _pane.GoAsync(_root);
        Assert.Equal("4 files, 1 folder, 556 B", _pane.Status);
        _pane.Select([_pane.Rows[0], Row("B.zip")]);   // ".." is never part of a selection.
        Assert.Equal("1 of 5 selected, 500 B", _pane.Status);
        _pane.ShowHidden = false;
        Assert.DoesNotContain(".hidden", Names);
        Assert.Equal("1 hidden", _pane.HiddenNote);
        Assert.Equal(["B.zip"], _asked);
        File.SetAttributes(Path.Combine(_root, "file9.txt"), FileAttributes.Hidden);   // What Windows itself calls hidden.
        await _pane.RefreshAsync();
        Assert.DoesNotContain("file9", Names);
        Assert.Equal("2 hidden", _pane.HiddenNote);
        _pane.ShowHidden = true;
        Assert.Equal((true, true, false), (Row("file9.txt").IsHidden, Row(".hidden").IsHidden, Row("file10.txt").IsHidden));
    }

    [Fact]
    public async Task Goes_up_back_and_forward()
    {
        await _pane.GoAsync(_root);
        Assert.False(_pane.CanGoBack);
        Assert.True(await _pane.OpenAsync(Row("sub")));
        Assert.True(await _pane.UpAsync());
        Assert.Equal(["sub"], _asked);   // The folder we came from is selected.
        Assert.False(_keep);
        Assert.True(await _pane.BackAsync());
        Assert.Equal(Path.Combine(_root, "sub"), _pane.Path);
        Assert.True(await _pane.BackAsync());
        Assert.False(await _pane.BackAsync());
        Assert.True(await _pane.ForwardAsync());
        Assert.Equal(Path.Combine(_root, "sub"), _pane.Path);
        await _pane.OpenAsync(Row("deep"));
        Assert.False(_pane.CanGoForward);   // A new way ends the old one.
        await _pane.HomeAsync();
        Assert.Equal(_root, _pane.Path);
        Assert.False(await _pane.OpenAsync(Row("B.zip")));   // A file: the view transfers it.
    }

    [Fact]
    public async Task A_folder_that_cannot_be_read_leaves_the_pane_where_it_was()
    {
        await _pane.GoAsync(_root);
        Assert.False(await _pane.GoAsync(Path.Combine(_root, "gone")));
        Assert.Equal(_root, _pane.Path);
        Assert.Contains("gone", _pane.Error);
        Assert.False(_pane.CanGoBack);
        Assert.False(_pane.IsBusy);
        await _pane.RefreshAsync();
        Assert.Null(_pane.Error);
    }

    [Fact]
    public async Task Understands_typed_paths()
    {
        await _pane.GoAsync(_root);
        Assert.True(await _pane.GoToTypedAsync(@"sub\deep"));
        Assert.Equal(Path.Combine(_root, "sub", "deep"), _pane.Path);
        Assert.True(await _pane.GoToTypedAsync(".."));
        Assert.Equal(Path.Combine(_root, "sub"), _pane.Path);
        Assert.True(await _pane.GoToTypedAsync($"  \"{_root}\" "));
        Assert.True(await _pane.GoToTypedAsync("%WINDIR%"));
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.Windows), _pane.Path, ignoreCase: true);
        Assert.True(await _pane.RootAsync());
        Assert.True(await _pane.GoToTypedAsync("drives"));
        Assert.Equal("Drives", _pane.PathText);
        Assert.False(_pane.IsInFolder);
        Assert.DoesNotContain(_pane.Rows, r => r.IsParent);
        Assert.Contains("drive", _pane.Status);
        Assert.True(await _pane.GoToTypedAsync("C:"));
        Assert.Equal(@"C:\", _pane.Path);
        Assert.True(await _pane.GoToTypedAsync("~"));
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), _pane.Path);
    }

    /// <summary>Lists when told to, so a test decides what happens meanwhile.</summary>
    private sealed class Slow(LocalSource inner) : IFileSource
    {
        public Queue<TaskCompletionSource> Gates { get; } = new();
        public async Task<(IReadOnlyList<FileEntry>, int)> ListCountingAsync(string path, CancellationToken ct = default)
        {
            if (Gates.TryDequeue(out var gate)) await gate.Task;
            return (await inner.ListAsync(path), 0);   // Too late to be cancelled, as an answer already on its way is.
        }
        public string DisplayName => inner.DisplayName;
        public Task<IReadOnlyList<FileEntry>> ListAsync(string path, CancellationToken ct = default) => inner.ListAsync(path, ct);
        public Task<FileEntry?> FindAsync(string path, CancellationToken ct = default) => inner.FindAsync(path, ct);
        public Task<bool> IsFolderAsync(string path, CancellationToken ct = default) => inner.IsFolderAsync(path, ct);
        public Task<string> RealFolderAsync(string path, CancellationToken ct = default) => inner.RealFolderAsync(path, ct);
        public Task MakeDirectoryAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenameAsync(string from, string to, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MakeFileAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveFileAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveRecursiveAsync(string path, CancellationToken ct = default, bool namedInFull = false) => throw new NotSupportedException();
        public Task RemoveEmptyFolderAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> HomeDirectoryAsync(CancellationToken ct = default) => inner.HomeDirectoryAsync(ct);
        public string Join(string folder, string name) => inner.Join(folder, name);
        public string Parent(string path) => inner.Parent(path);
        public string LastComponent(string path) => inner.LastComponent(path);
    }

    [Fact]
    public Task What_is_selected_during_a_refresh_stays_selected() => Ui.RunAsync(async () =>
    {
        var slow = new Slow(new LocalSource(new OnlyInside(_root), _root));
        _pane.Attach(slow);
        await _pane.GoAsync(_root);
        var gate = new TaskCompletionSource();
        slow.Gates.Enqueue(gate);
        var refresh = _pane.RefreshAsync();
        Assert.True(_pane.IsBusy);
        _pane.Select([Row("B.zip"), Row("file9.txt")]);
        gate.SetResult();
        Assert.True(await refresh);
        Assert.Equal(["B.zip", "file9.txt"], _asked);
        Assert.True(_keep);
    });

    [Fact]
    public Task A_slow_folder_never_replaces_a_later_one() => Ui.RunAsync(async () =>
    {
        var slow = new Slow(new LocalSource(new OnlyInside(_root), _root));
        _pane.Attach(slow);
        await _pane.GoAsync(_root);
        var gate = new TaskCompletionSource();
        slow.Gates.Enqueue(gate);
        var first = _pane.GoAsync(Path.Combine(_root, "sub"));
        await Ui.UntilAsync(() => slow.Gates.Count == 0, "the first folder to be read");   // Or the gate would stop the second one.
        Assert.True(await _pane.GoAsync(Path.Combine(_root, "sub", "deep")));
        gate.SetResult();
        Assert.False(await first);
        Assert.EndsWith("deep", _pane.Path);
        Assert.False(_pane.IsBusy);
    });

    [Fact]
    public Task An_answer_that_comes_after_the_end_of_the_connection_shows_nothing() => Ui.RunAsync(async () =>
    {
        var slow = new Slow(new LocalSource(new OnlyInside(_root), _root));
        _pane.Attach(slow);
        var gate = new TaskCompletionSource();
        slow.Gates.Enqueue(gate);
        var late = _pane.GoAsync(_root);
        await Ui.UntilAsync(() => slow.Gates.Count == 0, "the folder to be read");
        _pane.Attach(null);
        Assert.False(_pane.IsBusy);
        gate.SetResult();
        Assert.False(await late);
        Assert.Empty(_pane.Rows);
        Assert.Equal("", _pane.Path);
        Assert.False(_pane.IsBusy);
    });
}
