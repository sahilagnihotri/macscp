using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MacSCP.Core.Files;

/// <summary>The file calls .NET has no equivalent for: open without following a link, link count, and where a path really leads.</summary>
internal static partial class NativeFile
{
    private const uint GenericWrite = 0x40000000, FileReadAttributes = 0x80, OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000, Overlapped = 0x40000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Information
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh,
                    VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out Information info);

    /// <summary>
    /// Opens an existing part file for writing, only if it is a plain file with a single link: never a symbolic
    /// link, a junction, a folder, or a hard link that would also write into another file. The check is made on
    /// the open handle, so the path cannot be swapped in between. Null when the file does not qualify.
    /// </summary>
    public static SafeFileHandle? OpenPart(string path)
    {
        var handle = CreateFile(Extended(path), GenericWrite | FileReadAttributes, 0, 0, OpenExisting, OpenReparsePoint | Overlapped, 0);
        if (handle.IsInvalid) { handle.Dispose(); return null; }
        const uint unwanted = (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory);
        if (GetFileInformationByHandle(handle, out var info) && (info.Attributes & unwanted) == 0 && info.Links == 1) return handle;
        handle.Dispose();
        return null;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetFileInformationByHandle(SafeFileHandle file, int kind, void* info, uint length);

    /// <summary>
    /// Deletes a part file, only if it is a plain file with a single link that nobody has open: a transfer shares its part
    /// file with no one. Checked and deleted on one open handle, so nothing can be swapped in between. False when it stays.
    /// </summary>
    public static unsafe bool RemovePart(string path)
    {
        const uint delete = 0x00010000, unwanted = (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory);
        const int disposition = 4;   // FileDispositionInfo, which holds one byte.
        using var handle = CreateFile(Extended(path), delete | FileReadAttributes, 0, 0, OpenExisting, OpenReparsePoint, 0);
        byte yes = 1;
        return !handle.IsInvalid && GetFileInformationByHandle(handle, out var info) && (info.Attributes & unwanted) == 0 && info.Links == 1 && SetFileInformationByHandle(handle, disposition, &yes, 1);
    }

    /// <summary>
    /// Marks a file as one from the internet, as a browser does, so that Windows checks a program before it runs. Says nothing
    /// about where it came from: the mark travels with the file. Changes the time of the file. A disk that cannot keep the mark goes without.
    /// </summary>
    public static void MarkAsForeign(string path)
    {
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
    }

    /// <summary>Why the file cannot be replaced by another one now (in use, no right to), or null. Changes nothing.</summary>
    public static string? WhyNotReplaceable(string path)
    {
        const uint delete = 0x00010000, shareAll = 7;
        using var handle = CreateFile(Extended(path), delete, shareAll, 0, OpenExisting, OpenReparsePoint, 0);
        return handle.IsInvalid ? new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message : null;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathName(SafeFileHandle file, char* buffer, uint length, uint flags);

    /// <summary>The path of a folder with junctions and links resolved, in the "\\\\?\\" form.</summary>
    public static string RealFolder(string path)
    {
        const uint shareAll = 7, backupSemantics = 0x02000000;
        using var handle = CreateFile(Extended(path), FileReadAttributes, shareAll, 0, OpenExisting, backupSemantics, 0);
        if (!handle.IsInvalid) return RealPath(handle, path);
        const int fileNotFound = 2, pathNotFound = 3, accessDenied = 5;
        int error = Marshal.GetLastPInvokeError(); var message = new System.ComponentModel.Win32Exception(error).Message;
        throw error switch { fileNotFound or pathNotFound => new DirectoryNotFoundException(message), accessDenied => new UnauthorizedAccessException(message), _ => new IOException(message) };
    }

    /// <summary>True when the open file is the one of that name in that real folder, so no link was followed to reach it.</summary>
    public static bool IsIn(SafeFileHandle file, string path, string realFolder) =>
        string.Equals(RealPath(file, path), realFolder.TrimEnd('\\') + "\\" + Path.GetFileName(Path.GetFullPath(path)), StringComparison.OrdinalIgnoreCase);

    private static unsafe string RealPath(SafeFileHandle handle, string path)
    {
        var buffer = new char[32768];   // The longest path Windows has.
        uint n;
        fixed (char* b = buffer) n = GetFinalPathName(handle, b, (uint)buffer.Length, 0);
        if (n == 0) throw new IOException(new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message);
        return n < buffer.Length ? new(buffer, 0, (int)n) : throw new IOException($"The real path of {path} is too long");
    }

    // Lifts the 260 character limit, which only managed file calls lift by themselves.
    private static string Extended(string path)
    {
        path = Path.GetFullPath(path);
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
             : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }
}
