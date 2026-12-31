using MacSCP.Core.Files;
using MacSCP.Core.Sftp;
using MacSCP.Core.Transfers;

namespace MacSCP.Core.Editing;

/// <summary>A file of the server that is open in an editor of this PC. Not safe for use by several threads.</summary>
public sealed class EditedFile
{
    private readonly FileEntry _opened;
    private FileStamp? _seen, _sending, _failed, _waiting;
    private bool _again;

    internal EditedFile(string folder, string remotePath, FileEntry opened) =>
        (Folder, RemotePath, _opened, Server, LocalPath) = (folder, remotePath, opened, FileStamp.Of(opened), Path.Combine(folder, PosixPath.LastComponent(remotePath)));

    internal string Folder { get; }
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

    private FileStamp? Now()
    {
        try { var f = new FileInfo(LocalPath); return f.Exists ? new(f.Length, f.LastWriteTimeUtc) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public TransferRequest Download() => new(TransferDirection.Download, LocalPath, RemotePath);

    /// <summary>The copy is here and the editor may start.</summary>
    public void Arrived() { MarkAsForeign(); _seen = Sent = Now(); }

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
        return new(TransferDirection.Upload, LocalPath, RemotePath, Replaces: Server, TargetFolder: PosixPath.Parent(RemotePath), Like: _opened);
    }

    /// <summary>The upload waits, because the connection is gone or the user stopped it.</summary>
    public void Waits() => _waiting = Now();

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
        Server = server ?? new(-1, DateTimeOffset.MinValue);
        _sending = null;
    }

    /// <summary>A failed upload was started again by hand and arrived. Counts when the copy is what the server has now.</summary>
    public void SavedLater(FileStamp server)
    {
        if (Now() is not { } now || now.Size != server.Size || (now.Modified - server.Modified).Duration() >= TimeSpan.FromSeconds(1)) return;
        (Sent, Server, _failed) = (now, server, null);
    }

    /// <summary>The upload did not happen. It is tried again after the next save, or after <see cref="SendAgain"/>.</summary>
    public void NotSaved() { if (_sending is not null) (_failed, _sending) = (_sending, null); }

    public void SendAgain() => _again = true;
}

/// <summary>The private folders with the copies. Each file has its own, so names cannot clash and an editor sees nothing else.</summary>
public sealed class EditFolder(string root)
{
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacSCP", "edit");

    public EditedFile Open(string remotePath, FileEntry entry)
    {
        var name = PosixPath.LastComponent(remotePath);
        if (WindowsNames.Problem(name) is { } problem) throw MacScpException.Local($"Cannot edit \"{name}\": {problem}");
        if (entry.Kind != FileKind.File) throw MacScpException.Local($"{remotePath} is not a regular file");
        var folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        try { Directory.CreateDirectory(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw MacScpException.Local($"Cannot create {folder}: {e.Message}", e); }
        return new(folder, remotePath, entry);
    }

    /// <summary>Deletes the copy. False when it holds changes the server does not have, or is still in use: then it stays.</summary>
    public bool Close(EditedFile file)
    {
        if (file.IsSending || file.HasUnsent && File.Exists(file.LocalPath)) return false;
        // Only what this class made: a folder with a name of ours, directly below the root.
        if (Path.GetDirectoryName(file.Folder) != Path.TrimEndingDirectorySeparator(root) || !Guid.TryParseExact(Path.GetFileName(file.Folder), "N", out _)) return false;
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
