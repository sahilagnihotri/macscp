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

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathName(SafeFileHandle file, char* buffer, uint length, uint flags);

    /// <summary>The path of a folder with junctions and links resolved, in the "\\\\?\\" form.</summary>
    public static unsafe string RealFolder(string path)
    {
        const uint shareAll = 7, backupSemantics = 0x02000000;
        using var handle = CreateFile(Extended(path), FileReadAttributes, shareAll, 0, OpenExisting, backupSemantics, 0);
        var buffer = stackalloc char[1024];
        uint n = handle.IsInvalid ? 0 : GetFinalPathName(handle, buffer, 1024, 0);
        if (n == 0) throw new IOException(new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message);
        if (n < 1024) return new(buffer, 0, (int)n);
        fixed (char* large = new char[n]) return new(large, 0, (int)GetFinalPathName(handle, large, n, 0));
    }

    // Lifts the 260 character limit, which only managed file calls lift by themselves.
    private static string Extended(string path)
    {
        path = Path.GetFullPath(path);
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
             : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }
}
