using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MacSCP.Core.Files;
using MacSCP.Core.Sftp;
using Microsoft.Win32.SafeHandles;

namespace MacSCP.Core.Editing;

/// <summary>Whose file a copy is. No secrets: this is written to the disk.</summary>
public sealed record EditOrigin(string Host, int Port, string User)
{
    internal bool Is(EditOrigin? other) => other is not null && string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase) && Port == other.Port && User == other.User;
}

/// <summary>What is known about a copy when the app that made it is gone.</summary>
internal sealed record EditRecord
{
    public EditOrigin? Origin { get; init; }
    public string RemotePath { get; init; } = "";
    /// <summary>The file on the server as it was opened or last saved.</summary>
    public long ServerSize { get; init; }
    public DateTimeOffset ServerModified { get; init; }
    /// <summary>Its rights and owner, for the case that it is gone by then. Null in the records of older versions.</summary>
    public int? ServerMode { get; init; }
    public int? ServerUid { get; init; }
    public int? ServerGid { get; init; }
    /// <summary>The download was complete. Before that the folder holds nothing of the user.</summary>
    public bool Arrived { get; init; }
    /// <summary>SHA-256 of the content that the server is known to have. Null when that is not certain.</summary>
    public string? Sha256 { get; init; }
    /// <summary>The user was asked about this copy and wants to keep it.</summary>
    public bool Kept { get; init; }
    /// <summary>The same after a login to its server, where it could have been sent.</summary>
    public bool KeptAfterLogin { get; init; }
}

/// <summary>
/// The record of one copy and the lock that says a running app looks after it: "ID.json" and "ID.lock" beside the folder "ID".
/// Not in the folder, where a file of the server can have the same name and where an editor would show them.
/// Windows takes the lock away with the process, however that ends.
/// </summary>
internal sealed class EditNote : IDisposable
{
    private readonly FileStream _lock;
    private EditNote(string folder, FileStream l) => (Folder, _lock) = (folder, l);
    public string Folder { get; }
    private string Record => Folder + ".json";

    /// <summary>Null when a running app has it.</summary>
    public static EditNote? TryTake(string folder) { try { return Take(folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } }

    // Nobody else can open it, because only deleting is shared.
    public static EditNote Take(string folder) => new(folder, new(folder + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.Delete, 1, FileOptions.DeleteOnClose));

    /// <summary>Null when there is none, and when it is damaged or cannot be what this app wrote.</summary>
    public EditRecord? Read()
    {
        try
        {
            if (new FileInfo(Record).Length > 1 << 20) return null;
            var r = JsonSerializer.Deserialize<EditRecord>(File.ReadAllBytes(Record));
            if (r is null or { Kept: true }) return r;
            bool good = IsUsable(r);
            return good ? r : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return null; }
    }

    internal static bool IsUsable(EditRecord r) => r.Origin is { Host.Length: > 0, User: not null } && r.RemotePath is ['/', ..] && WindowsNames.Problem(PosixPath.LastComponent(r.RemotePath)) is null;

    /// <summary>All or nothing. Not forced to the disk: after a power cut a damaged record only means one question more.</summary>
    public void Write(EditRecord record)
    {
        var fresh = Folder + ".tmp";
        try
        {
            File.WriteAllBytes(fresh, JsonSerializer.SerializeToUtf8Bytes(record));
            File.Move(fresh, Record, overwrite: true);
        }
        // An old record could call a changed copy unchanged. None at all cannot.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Delete(); }
    }

    public void Delete()
    {
        foreach (var path in new[] { Record, Folder + ".tmp" })
            try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose() => _lock.Dispose();
}

/// <summary>A copy that no running app looks after, and that may hold changes the server does not have. Nobody else gets it until it is disposed.</summary>
public sealed class Leftover : IDisposable
{
    private readonly EditNote _note;
    private readonly EditRecord? _record;

    internal Leftover(EditNote note, EditRecord? record, IReadOnlyList<FileSystemInfo> entries)
    {
        (_note, _record) = (note, record);
        var known = record is null ? null : PosixPath.LastComponent(record.RemotePath);
        var file = entries.FirstOrDefault(e => e.Name == known) ?? entries.OfType<FileInfo>().FirstOrDefault() ?? entries[0];
        Name = known ?? file.Name;
        Modified = file.LastWriteTimeUtc;
    }

    public string Folder => _note.Folder;
    public string Name { get; }
    /// <summary>When the copy was last saved.</summary>
    public DateTimeOffset Modified { get; }
    /// <summary>Null when there is no usable record, as for the copies of older versions.</summary>
    public EditOrigin? Origin => _record?.Origin;
    public string? RemotePath => _record?.RemotePath;

    /// <summary>The folder itself or something in it leads elsewhere. This app makes no links there, so it is not the one to delete them.</summary>
    public bool HoldsLinks => IsLink(new DirectoryInfo(Folder)) || Holds(new(Folder));

    private static bool IsLink(FileSystemInfo e) => e.Attributes.HasFlag(FileAttributes.ReparsePoint);
    private static bool Holds(DirectoryInfo folder) => folder.EnumerateFileSystemInfos().Any(e => IsLink(e) || e is DirectoryInfo d && Holds(d));

    /// <summary>It is known where on the server the copy belongs, and it is a plain file in its own folder.</summary>
    public bool CanSend => _record is { Arrived: true, Origin: not null } && new FileInfo(Path.Combine(Folder, Name)) is { Exists: true } f && !IsLink(f) && !IsLink(new DirectoryInfo(Folder));

    /// <summary>The copy as an edited file again, whose first check sends it. It must go to <see cref="Origin"/> and nowhere else. Null when it cannot be sent.</summary>
    public EditedFile? Reopen() => CanSend ? new(_note, _record!) : null;

    /// <summary>The copy stays. Nobody is asked about it again at the start, and after the answer of a login not there either.</summary>
    public void Keep(bool afterLogin = false) { _note.Write((_record ?? new()) with { Kept = true, KeptAfterLogin = afterLogin || _record is { KeptAfterLogin: true } }); Dispose(); }

    /// <summary>The folder was deleted.</summary>
    public void Gone() { if (!Directory.Exists(Folder)) _note.Delete(); Dispose(); }

    public void Dispose() => _note.Dispose();
}

public sealed partial class EditFolder
{
    /// <summary>
    /// Looks at the copies that no running app looks after. Those the server has are deleted. The others are returned,
    /// except those the user wanted to keep.
    /// </summary>
    /// <param name="server">After a login: only the copies from there that can be sent, also those that were kept at the start.</param>
    public IReadOnlyList<Leftover> FindLeftovers(EditOrigin? server = null)
    {
        var result = new List<Leftover>();
        List<string> names;
        try
        {
            var all = new DirectoryInfo(root);
            if (!all.Exists || all.Attributes.HasFlag(FileAttributes.ReparsePoint)) return result;
            names = [.. all.GetFileSystemInfos().Select(e => Path.GetFileNameWithoutExtension(e.Name)).Where(IsOurs).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return result; }
        foreach (var name in names)
        {
            if (EditNote.TryTake(Path.Combine(root, name)) is not { } note) continue;
            Leftover? found = null;
            try { found = Look(note, server); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // In use just now. The next start looks again.
            if (found is null) note.Dispose(); else result.Add(found);
        }
        return result;
    }

    private static Leftover? Look(EditNote note, EditOrigin? server)
    {
        var folder = new DirectoryInfo(note.Folder);
        if (!folder.Exists) { note.Delete(); return null; }
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;   // Not made by this app.
        var record = note.Read();
        if (server is not null && !server.Is(record?.Origin)) return null;
        var entries = folder.GetFileSystemInfos();
        if (record is { Kept: true })
        {
            if (server is null || record.KeptAfterLogin || entries.Length == 0 || !EditNote.IsUsable(record)) return null;
            var kept = new Leftover(note, record, entries);
            return kept.CanSend && (record.Sha256 is null || CopyFile.Hash(Path.Combine(note.Folder, kept.Name)) != record.Sha256) ? kept : null;
        }
        // A download that did not finish. Everything of the user is still on the server.
        if (record is { Arrived: false } && entries.All(e => e is FileInfo && e.Name.EndsWith(SftpSession.PartSuffix, StringComparison.Ordinal)))
            foreach (var part in entries) part.Delete();
        else if (entries.Length > 0
              && !(record is { Sha256: { } hash } && entries is [FileInfo copy] && copy.Name == PosixPath.LastComponent(record.RemotePath) && CopyFile.DeleteIfSame(copy.FullName, hash)))
        {
            var left = new Leftover(note, record, entries);
            return server is null || left.CanSend ? left : null;
        }
        folder.Delete();   // Only when it is empty.
        note.Delete();
        return null;
    }
}

internal static partial class CopyFile
{
    /// <summary>Reading more at each save would hold up the window. Such a copy counts as changed.</summary>
    internal const long Largest = 64 << 20;

    /// <summary>The SHA-256 of a file, or null when it cannot be read or is too large.</summary>
    public static string? Hash(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return file.Length > Largest ? null : Convert.ToHexStringLower(SHA256.HashData(file));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetFileInformationByHandle(SafeFileHandle file, int kind, int* information, uint size);

    /// <summary>
    /// Deletes a file with exactly this content. An editor may still have it open, so nobody can write to it or swap it
    /// between the look and the delete. False when it differs, is a link or cannot be opened that way.
    /// </summary>
    public static unsafe bool DeleteIfSame(string path, string hash)
    {
        const uint genericRead = 0x80000000, delete = 0x00010000, shareRead = 1, openExisting = 3, openReparsePoint = 0x00200000;
        const int dispositionInfo = 4;
        using var handle = CreateFile(@"\\?\" + Path.GetFullPath(path), genericRead | delete, shareRead, 0, openExisting, openReparsePoint, 0);
        if (handle.IsInvalid || (File.GetAttributes(handle) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return false;
        using var file = new FileStream(handle, FileAccess.Read);
        if (Convert.ToHexStringLower(SHA256.HashData(file)) != hash) return false;
        int yes = 1;
        if (!SetFileInformationByHandle(handle, dispositionInfo, &yes, sizeof(int))) throw new IOException(new Win32Exception(Marshal.GetLastPInvokeError()).Message);
        return true;
    }
}
