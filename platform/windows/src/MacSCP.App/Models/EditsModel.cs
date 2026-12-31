using System.Collections.ObjectModel;
using System.IO;
using MacSCP.Core;
using MacSCP.Core.Editing;
using MacSCP.Core.Files;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Models;

/// <summary>A file of the server that is open in an editor.</summary>
public sealed class EditRow(EditedFile file) : Observable
{
    internal EditedFile File { get; } = file;
    /// <summary>The job that brings the copy or sends it back, while there is one.</summary>
    internal Guid? Job { get; set; }
    internal string Program { get; set; } = "";
    public string Name => File.Name;
    public string RemotePath => File.RemotePath;
    public string LocalPath => File.LocalPath;
    public bool IsHere => File.Sent is not null;
    public string State { get; private set => Set(ref field, value); } = "Opening";
    /// <summary>The server does not have the last save.</summary>
    public bool IsProblem { get; private set => Set(ref field, value); }
    public bool CanSend => IsProblem && IsHere;
    public override string ToString() => $"{Name}, {State}";

    internal void Tell(string state, bool problem = false) { (State, IsProblem) = (state, problem); Raise(nameof(IsHere)); Raise(nameof(CanSend)); }
}

/// <summary>
/// Files of the server that are open in an editor of this PC. An editor is another program that says nothing, so the
/// copies are looked at once a second and each save goes back through the queue. Used on the UI thread only.
/// </summary>
public sealed class EditsModel : Observable
{
    /// <summary>Above this an editor gets slow, and every save sends the whole file.</summary>
    internal const long Large = 20 << 20;

    private readonly Profile _profile;
    private readonly IDialogs _dialogs;
    private readonly TransfersModel _transfers;
    private readonly Func<IFileSource?> _server;
    private readonly Action<string, string> _start;
    private readonly EditFolder _folder;
    private readonly Dictionary<Guid, EditRow> _jobs = [];
    private bool _watching;

    internal EditsModel(Profile profile, IDialogs dialogs, TransfersModel transfers, Func<IFileSource?> server, Action<string, string>? start)
    {
        (_profile, _dialogs, _transfers, _server, _start, _folder) = (profile, dialogs, transfers, server, start ?? Editors.Start, new(profile.EditRoot));
        Rows.CollectionChanged += (_, _) => Raise(nameof(Any));
    }

    public ObservableCollection<EditRow> Rows { get; } = [];
    public bool Any => Rows.Count > 0;
    internal TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The program to edit with. Asks the first time, when the program is gone, and when the user wants another one.</summary>
    private string? Program(string name, bool choose)
    {
        var usual = _profile.LoadState().Editor;
        if (!choose && usual.Length > 0 && File.Exists(usual)) return usual;
        if (_dialogs.AskEditor(name, Editors.Find(), usual.Length > 0 ? usual : null, !choose) is not { } answer) return null;
        if (answer.Remember) _profile.SaveState(_profile.LoadState() with { Editor = answer.Program });
        return answer.Program;
    }

    private void Start(string program, string file)
    {
        try { _start(program, file); }
        catch (MacScpException e) { _dialogs.Error("The editor does not start", e.Message); }
    }

    /// <summary>A file of this PC is opened where it is.</summary>
    public void EditHere(string path, bool choose) { if (Program(Path.GetFileName(path), choose) is { } program) Start(program, path); }

    /// <param name="folder">Where the list on screen was read, without links.</param>
    public async Task EditThereAsync(RemoteSource source, string folder, Row row, bool choose)
    {
        if (_transfers.Queue is not { } queue || Program(row.Name, choose) is not { } program) return;
        try
        {
            var path = source.Join(folder, row.Name);
            // What a link points at is edited. Saving to the link itself would put a file in its place.
            if (row.IsLink) path = await source.Session.RealPathAsync(path);
            var entry = await source.FindAsync(path) ?? throw MacScpException.NoSuchFile(path);
            if (_transfers.Queue != queue) return;   // Disconnected meanwhile.
            if (Rows.FirstOrDefault(r => r.RemotePath == path) is { } open)
            {
                open.Program = program;
                if (open.IsHere) Start(program, open.LocalPath);
                return;
            }
            if (entry.Size > Large && !_dialogs.Confirm($"\"{row.Name}\" has {Format.Size(entry.Size)}", "All of it is downloaded to edit it, and each save sends all of it back.", "Edit")) return;
            if (_transfers.Queue != queue) return;
            var file = new EditRow(_folder.Open(path, entry)) { Program = program };
            Rows.Add(file);
            Queue(queue, file, file.File.Download(), PosixPath.Parent(path));
            if (!_watching) _ = WatchAsync();
        }
        catch (MacScpException e) { _dialogs.Error($"Cannot edit \"{row.Name}\"", e.Message); }
    }

    private void Queue(TransferQueue queue, EditRow row, TransferRequest request, string? from)
    {
        var id = queue.Enqueue([request], from)[0];
        _jobs[id] = row;
        row.Job = id;
    }

    private async Task WatchAsync()
    {
        _watching = true;
        try
        {
            while (Rows.Count > 0)
            {
                await Task.Delay(Pause);
                if (_transfers.Queue is not { } queue) continue;
                foreach (var row in Rows.ToList())
                {
                    if (row.File.Check() is not { } upload) continue;
                    row.Tell("Saving to the server");
                    Queue(queue, row, upload, null);
                }
            }
        }
        finally { _watching = false; }
    }

    internal async Task EndedAsync(TransferJob job)
    {
        if (!_jobs.TryGetValue(job.Id, out var row) || !Rows.Contains(row)) return;
        bool current = row.Job == job.Id, done = job.State == TransferState.Done;
        if (job.Request.Direction == TransferDirection.Download)
        {
            if (done && !row.IsHere)
            {
                row.Job = null;
                row.File.Arrived();
                row.Tell("Open. Each save goes to the server");
                Start(row.Program, row.LocalPath);
            }
            else if (job.State == TransferState.Failed) row.Tell("Not opened: " + job.Reason, true);
            else if (!done) Forget(row);
            return;
        }
        if (!done)
        {
            if (!current) return;
            row.Job = null;
            row.File.NotSaved();
            row.Tell(job.State == TransferState.Cancelled ? "Not saved to the server: cancelled" : "Not saved to the server: " + job.Reason, true);
            return;
        }
        // "Keep both" sent it under another name. The file that was opened is still someone else's.
        var other = job.DestinationName is { } name && name != row.Name ? name : null;
        var now = other is null ? await StampAsync(row) : null;
        if (!Rows.Contains(row)) return;
        if (current)
        {
            row.Job = null;
            row.File.Saved(now is not null && now.Size == job.TotalBytes ? now : null);
        }
        else if (now is not null) row.File.SavedLater(now);
        if (row.File.HasUnsent && !current) return;
        row.Tell(other is null ? $"Saved to the server at {DateTime.Now:T}" : $"Saved to the server as \"{other}\"");
    }

    private async Task<FileStamp?> StampAsync(EditRow row)
    {
        try { return _server() is { } s && await s.FindAsync(row.RemotePath) is { Kind: FileKind.File } e ? FileStamp.Of(e) : null; }
        catch (MacScpException) { return null; }
    }

    public void OpenAgain(EditRow row) { if (row.IsHere) Start(row.Program, row.LocalPath); }
    public void SendAgain(EditRow row) => row.File.SendAgain();

    /// <summary>Later saves stay on this PC.</summary>
    public void Stop(EditRow row)
    {
        if (row.File.IsSending && !_dialogs.Confirm($"\"{row.Name}\" is being saved to the server", $"That stops now. Your copy stays in {row.LocalPath}.", "Stop", danger: true)) return;
        if (!row.File.IsSending && row.File.HasUnsent && !_dialogs.Confirm($"The server does not have your last changes to \"{row.Name}\"", $"Your copy stays in {row.LocalPath}.", "Stop", danger: true)) return;
        if (row.Job is { } job) _transfers.Queue?.Cancel(job);
        Forget(row);
    }

    private void Forget(EditRow row)
    {
        Rows.Remove(row);
        foreach (var id in _jobs.Where(j => j.Value == row).Select(j => j.Key).ToList()) _jobs.Remove(id);
        _folder.Close(row.File);
    }

    /// <summary>What someone who leaves should know, or null.</summary>
    internal static string? Warning(IReadOnlyList<EditRow> rows)
    {
        if (rows.Count == 0) return null;
        var unsent = rows.Where(r => r.File.IsSending || r.File.HasUnsent).ToList();
        var text = "What you save in the editor from now on stays on this PC.";
        if (unsent.Count > 0) text += "\n\nThe server does not have your last changes to these. The copies stay here:\n" + string.Join("\n", unsent.Take(8).Select(r => r.LocalPath)) + (unsent.Count > 8 ? "\n..." : "");
        return text;
    }

    internal static bool IsUnsent(EditRow row) => row.File.IsSending || row.File.HasUnsent;

    /// <summary>The session ends. Copies the server has are deleted, the others stay.</summary>
    internal void End()
    {
        foreach (var row in Rows.ToList()) { row.File.NotSaved(); Forget(row); }
    }
}
