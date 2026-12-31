using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MacSCP.Core.Files;

/// <summary>The two file calls .NET has no equivalent for: open without following a link, and link count.</summary>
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

    // Lifts the 260 character limit, which only managed file calls lift by themselves.
    private static string Extended(string path)
    {
        path = Path.GetFullPath(path);
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
             : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }
}
