using MacSCP.Core.Files;
using MacSCP.Core.Sftp;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Editing;

/// <summary>A file of the server that is open in an editor of this PC. Not safe for use by several threads.</summary>
public sealed class EditedFile
{
    private readonly FileEntry _opened;
    private FileStamp? _seen, _sending, _failed, _waiting;
    private readonly EditOrigin? _origin;
    private bool _again;

    internal EditedFile(EditNote note, EditOrigin? origin, string remotePath, FileEntry opened)
    {
        (Note, _origin, RemotePath, _opened, Server, LocalPath) = (note, origin, remotePath, opened, FileStamp.Of(opened), Path.Combine(note.Folder, PosixPath.LastComponent(remotePath)));
        Remember();
    }

    /// <summary>A copy that an earlier run left behind. The server does not have it, and its next check sends it.</summary>
    internal EditedFile(EditNote note, EditRecord record)
    {
        var name = PosixPath.LastComponent(record.RemotePath);
        (Note, _origin, RemotePath, LocalPath) = (note, record.Origin, record.RemotePath, Path.Combine(note.Folder, name));
        _opened = new(name, FileKind.File, record.ServerSize, record.ServerModified, record.ServerMode ?? NoRights, record is { ServerUid: { } uid, ServerGid: { } gid } ? (uid, gid) : null);
        Server = FileStamp.Of(_opened);
        (_seen, Sent) = (Now(), Nothing);
        Remember();   // No longer one that the user has put aside.
    }

    private const int NoRights = 0x180;   // octal 600, when an older version did not write them down: better too few than too many.
    private static readonly FileStamp Nothing = new(-1, DateTimeOffset.MinValue);

    internal EditNote Note { get; }
    internal string Folder => Note.Folder;
    public string LocalPath { get; }
    public string RemotePath { get; }
    public string Name => PosixPath.LastComponent(RemotePath);
    /// <summary>The file on the server as it was opened or last saved. Only that one is replaced without a question.</summary>
    public FileStamp Server { get; private set; }
    /// <summary>The copy as the server has it. Null until it arrived.</summary>
    public FileStamp? Sent { get; private set; }
    public bool IsSending => _sending is not null;
    /// <summary>The copy holds something the server does not have. Also true when the copy is gone or cannot be read: better a warning too many.</summary>
    public bool HasUnsent => Sent is not null && Now() != Sent;

    // For the next start, in case this one ends without a chance to tidy up. The hash is only there while the server surely has that content.
    private void Remember()
    {
        var hash = Sent is not null && _sending is null ? CopyFile.Hash(LocalPath) : null;
        if (Now() != Sent) hash = null;   // Saved again meanwhile.
        Note.Write(new() { Origin = _origin, RemotePath = RemotePath, ServerSize = Server.Size, ServerModified = Server.Modified, Arrived = Sent is not null, Sha256 = hash,
            ServerMode = _opened.Permissions, ServerUid = _opened.Owner?.Uid, ServerGid = _opened.Owner?.Gid });
    }

    private FileStamp? Now()
    {
        try { var f = new FileInfo(LocalPath); return f.Exists ? new(f.Length, f.LastWriteTimeUtc) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public TransferRequest Download() => new(TransferDirection.Download, LocalPath, RemotePath);

    /// <summary>The copy is here and the editor may start.</summary>
    public void Arrived() { MarkAsForeign(); _seen = Sent = Now(); Remember(); }

    // As a browser does for a download, so that programs which could run something in the file ask first.
    private void MarkAsForeign()
    {
        try
        {
            var time = File.GetLastWriteTimeUtc(LocalPath);
            File.WriteAllText(LocalPath + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            File.SetLastWriteTimeUtc(LocalPath, time);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }   // Not every disk can keep the mark.
    }

    /// <summary>
    /// Call about once a second. Gives an upload when the copy was saved and did not change since the last call, so
    /// that a file an editor is still writing is not sent. One upload at a time.
    /// </summary>
    public TransferRequest? Check()
    {
        if (Sent is null || Now() is not { } now) return null;   // Some editors delete the file for a moment while they save.
        bool still = now == _seen;
        _seen = now;
        if (!still || _sending is not null || (now == Sent || now == _failed) && !_again) return null;
        (_sending, _failed, _again) = (now, null, false);
        Remember();   // From now on nobody knows what the server has.
        return new(TransferDirection.Upload, LocalPath, RemotePath, Replaces: Server, TargetFolder: PosixPath.Parent(RemotePath), Like: _opened);
    }

    /// <summary>The upload waits, because the connection is gone or the user stopped it.</summary>
    public void Waits() => _waiting = Now();

    /// <summary>The upload that waited goes on, and takes what the copy holds by now. So that save needs no upload of its own.</summary>
    public void GoesOn() => (_sending, _waiting) = (Now() ?? _sending, null);

    /// <summary>True once after a save that came while the upload waits: time to try again.</summary>
    public bool SavedWhileWaiting()
    {
        if (_sending is null || _waiting is null || Now() is not { } now || now != _seen || now == _waiting) return false;
        _waiting = null;
        return true;
    }

    /// <summary>The upload arrived.</summary>
    /// <param name="server">What is on the server now, or null when it cannot be told. Then the next save asks.</param>
    public void Saved(FileStamp? server)
    {
        Sent = _sending ?? Sent;
        Server = server ?? Nothing;
        (_sending, _again) = (null, false);
        Remember();
    }

    /// <summary>A failed upload was started again by hand and arrived. Counts when the copy is what the server has now.</summary>
    public void SavedLater(FileStamp server)
    {
        if (Now() is not { } now || now.Size != server.Size || (now.Modified - server.Modified).Duration() >= TimeSpan.FromSeconds(1)) return;
        (Sent, Server, _failed) = (now, server, null);
        Remember();
    }

    /// <summary>The upload did not happen. It is tried again after the next save, or after <see cref="SendAgain"/>.</summary>
    public void NotSaved() { if (_sending is not null) (_failed, _sending) = (_sending, null); }

    /// <summary>During an upload it counts for the time after it, in case that one does not arrive.</summary>
    public void SendAgain() => _again = true;

    /// <summary>Whether <see cref="SendAgain"/> was called and nothing came of it yet. It counts as heard from now on.</summary>
    public bool TakeSendAgain() { bool again = _again; _again = false; return again; }
}

/// <summary>The private folders with the copies. Each file has its own, so names cannot clash and an editor sees nothing else.</summary>
public sealed partial class EditFolder(string root)
{
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacSCP", "edit");

    /// <param name="origin">Whose file it is, for a start after this app ended unexpectedly.</param>
    public EditedFile Open(string remotePath, FileEntry entry, EditOrigin? origin = null)
    {
        var name = PosixPath.LastComponent(remotePath);
        if (WindowsNames.Problem(name) is { } problem) throw MacScpException.Local($"Cannot edit \"{name}\": {problem}");
        if (entry.Kind != FileKind.File) throw MacScpException.Local($"{remotePath} is not a regular file");
        var folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        EditNote? note = null;
        try
        {
            Directory.CreateDirectory(root);
            note = EditNote.Take(folder);   // Before the folder, or another app that starts now could take it for a leftover.
            Directory.CreateDirectory(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { note?.Dispose(); throw MacScpException.Local($"Cannot create {folder}: {e.Message}", e); }
        return new(note, origin, remotePath, entry);
    }

    private static bool IsOurs(string name) => Guid.TryParseExact(name, "N", out _);

    /// <summary>Deletes the copy. False when it holds changes the server does not have, or is still in use: then it stays.</summary>
    public bool Close(EditedFile file)
    {
        try
        {
            bool gone = Remove(file);
            if (gone) file.Note.Delete();
            return gone;
        }
        finally { file.Note.Dispose(); }   // A copy that stays is a leftover from now on.
    }

    private bool Remove(EditedFile file)
    {
        if (file.IsSending || file.HasUnsent && File.Exists(file.LocalPath)) return false;
        // Only what this class made: a folder with a name of ours, directly below the root.
        if (Path.GetDirectoryName(file.Folder) != Path.TrimEndingDirectorySeparator(root) || !IsOurs(Path.GetFileName(file.Folder))) return false;
        try
        {
            File.Delete(file.LocalPath);
            // Of an opening that did not finish.
            if (file.Sent is null) foreach (var part in Directory.GetFiles(file.Folder, "*" + SftpSession.PartSuffix)) File.Delete(part);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        try { Directory.Delete(file.Folder, recursive: false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // A backup the editor put there. It may be the only one, so it stays.
        return true;
    }
}
