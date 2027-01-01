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
    /// <summary>It is here only to be sent, and no editor was started for it. So the row and the copy go once the server has it.</summary>
    internal bool IsOnlySent { get; set; }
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
    private readonly Action<string, string> _start;
    private readonly EditFolder _folder;
    private readonly Dictionary<Guid, EditRow> _jobs = [];
    private bool _watching;

    internal EditsModel(Profile profile, IDialogs dialogs, TransfersModel transfers, Action<string, string>? start)
    {
        (_profile, _dialogs, _transfers, _start, _folder) = (profile, dialogs, transfers, start ?? Editors.Start, new(profile.EditRoot));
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
                (open.Program, open.IsOnlySent) = (program, false);
                if (open.IsHere) Start(program, open.LocalPath);
                if (!open.IsProblem || open.IsHere) return;
                Stop(open);   // It did not open. This is another try.
                if (Rows.Contains(open)) return;
            }
            if (entry.Size > Large && !_dialogs.Confirm($"\"{row.Name}\" has {Format.Size(entry.Size)}", "All of it is downloaded to edit it, and each save sends all of it back.", "Edit")) return;
            if (_transfers.Queue != queue) return;
            var file = new EditRow(_folder.Open(path, entry, new(source.Session.Settings.Host, source.Session.Settings.Port, source.Session.Settings.Username))) { Program = program };
            Rows.Add(file);
            Queue(queue, file, file.File.Download(), PosixPath.Parent(path));
            if (!_watching) _ = WatchAsync();
        }
        catch (MacScpException e) { _dialogs.Error($"Cannot edit \"{row.Name}\"", e.Message); }
    }

    /// <summary>A copy of an earlier run goes to the file it came from, like any save: when that one has changed since, the user is asked.</summary>
    internal void Send(Leftover copy)
    {
        if (copy.Reopen() is not { } file) { copy.Dispose(); _dialogs.Error($"\"{copy.Name}\" was not sent", $"The copy is gone or is no plain file any more. Look here:\n{copy.Folder}"); return; }
        var row = new EditRow(file) { IsOnlySent = true };
        Rows.Add(row);
        row.Tell("Saving to the server");
        if (!_watching) _ = WatchAsync();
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
                    var upload = row.File.Check();
                    if (row.File.SavedWhileWaiting()) SendAgain(row);
                    if (upload is null) continue;
                    row.Tell("Saving to the server");
                    Queue(queue, row, upload, null);
                }
            }
        }
        finally { _watching = false; }
    }

    internal void Ended(TransferJob job)
    {
        if (!_jobs.TryGetValue(job.Id, out var row) || !Rows.Contains(row)) return;
        bool current = row.Job == job.Id, done = job.State == TransferState.Done;
        if (job.State == TransferState.Paused)
        {
            if (!current) return;
            // The queue put it aside after the user asked for another try. A pause by the user has no reason, and holds.
            bool again = row.File.TakeSendAgain() && job.Reason is not null;
            row.File.Waits();
            if (again) { SendAgain(row); return; }
            row.Tell((row.IsHere ? "Not saved to the server: paused" : "Not opened: paused") + (job.Reason is { } reason ? ", " + reason : ""), true);
            return;
        }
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
            if (job.State != TransferState.Failed) row.File.TakeSendAgain();   // The user has decided otherwise since.
            row.Tell(job.State == TransferState.Cancelled ? "Not saved to the server: cancelled" : "Not saved to the server: " + job.Reason, true);
            return;
        }
        // "Keep both" sent it under another name. The file that was opened is still someone else's.
        var other = job.DestinationName is { } name && name != row.Name ? name : null;
        var now = other is null ? job.Arrived : null;
        if (current)
        {
            row.Job = null;
            row.File.Saved(now);
        }
        else if (now is not null) row.File.SavedLater(now);
        if (row.File.HasUnsent && !current) return;
        if (row.IsOnlySent && !row.File.HasUnsent) { Forget(row); return; }   // The list of transfers says that it arrived, and under which name.
        row.Tell((other is null ? $"Saved to the server at {DateTime.Now:T}" : $"Saved to the server as \"{other}\"") + (job.Reason is { } remark ? ", but " + remark : ""));
    }

    public void OpenAgain(EditRow row)
    {
        if (!row.IsHere) return;
        if (row.Program.Length == 0) row.Program = Program(row.Name, false) ?? "";   // A copy of an earlier run.
        if (row.Program.Length == 0) return;
        row.IsOnlySent = false;
        Start(row.Program, row.LocalPath);
    }

    public void SendAgain(EditRow row)
    {
        if (row.Job is not { } job || !row.File.IsSending || _transfers.Queue is not { } queue) { row.File.SendAgain(); return; }
        row.Tell("Saving to the server");
        // The queue is asked, because the row may not have heard yet how the last try ended.
        switch (queue.Find(job)?.State)
        {
            case TransferState.Paused: row.File.GoesOn(); queue.Resume(job); break;
            case TransferState.Done: break;
            case { } state when state.IsActive(): row.File.SendAgain(); break;   // It may be about to fail.
            default:
                row.Job = null;   // What it reports later is old news.
                row.File.NotSaved();
                row.File.SendAgain();
                break;
        }
    }

    /// <summary>Later saves do not reach the server. The copy goes when the server has it.</summary>
    public void Stop(EditRow row)
    {
        if (row.File.IsSending && !_dialogs.Confirm($"\"{row.Name}\" is being saved to the server", $"That stops now. Your copy stays in {row.LocalPath}.", "Stop", danger: true)) return;
        if (!row.File.IsSending && row.File.HasUnsent && !_dialogs.Confirm($"The server does not have your last changes to \"{row.Name}\"", $"Your copy stays in {row.LocalPath}.", "Stop", danger: true)) return;
        if (row.Job is { } job && _transfers.Queue is { } queue)
        {
            queue.Cancel(job);
            // The part file is still being written. The row goes when that has ended.
            if (!row.IsHere && queue.Snapshot().Any(j => j.Id == job && j.State.IsActive())) return;
        }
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
        var text = "What you save in the editor from now on does not reach the server any more, and the copies that the server has are deleted. So save and close the files in the editor first.";
        if (unsent.Count > 0) text += "\n\nThe server does not have your last changes to these. The copies stay here:\n" + string.Join("\n", unsent.Take(8).Select(r => r.LocalPath)) + (unsent.Count > 8 ? "\n..." : "");
        return text;
    }

    internal static bool IsUnsent(EditRow row) => row.File.IsSending || row.File.HasUnsent;

    /// <summary>The session of these ends. Copies the server has are deleted, the others stay.</summary>
    internal void End(IReadOnlyList<EditRow> rows)
    {
        foreach (var row in rows) { row.File.NotSaved(); Forget(row); }
    }
}
