using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using MacSCP.Core.Files;

namespace MacSCP.App.Shell;

/// <summary>Deletes to the Recycle Bin. Where there is none, such as on a network drive, Windows asks first.</summary>
public sealed unsafe partial class RecycleBin : ILocalRemover
{
    private const uint Delete = 3;
    private const ushort Silent = 0x4, NoConfirmation = 0x10, AllowUndo = 0x40, NoErrorUi = 0x400, WarnIfPermanent = 0x4000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Operation
    {
        public nint Window;
        public uint Function;
        public char* From, To;
        public ushort Flags;
        public int Aborted;
        public nint Mappings;
        public char* Title;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHFileOperationW")]
    private static partial int FileOperation(Operation* operation);

    public void RemoveFile(string path) => Remove(path);
    public void RemoveTree(string path) => Remove(path);

    private static void Remove(string path)
    {
        // The shell reads "*" and "?" as wildcards, and a relative path by the current folder. Neither may get here.
        if (!Path.IsPathFullyQualified(path) || path.AsSpan().IndexOfAny("*?\0") >= 0) throw new IOException($"{path} cannot be deleted");
        // A list of paths, each ending in a zero, the list ending in one more.
        fixed (char* from = path + "\0\0")
        {
            var operation = new Operation { Function = Delete, From = from, Flags = Silent | NoConfirmation | AllowUndo | NoErrorUi | WarnIfPermanent };
            int result = FileOperation(&operation);
            if (operation.Aborted != 0) throw new IOException("Kept, because you chose not to delete it for good");
            if (result != 0) throw new IOException(result == 0x7C || path.Length >= 260 ? "The path is too long for the Recycle Bin" : result < 0x71 ? new Win32Exception(result).Message : $"Windows could not delete it (code 0x{result:X})");
        }
    }
}
