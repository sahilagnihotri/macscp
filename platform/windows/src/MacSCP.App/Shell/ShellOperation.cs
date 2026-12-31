using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace MacSCP.App.Shell;

/// <summary>The file operations of Explorer: with its progress window, its questions and its "Undo".</summary>
internal static unsafe partial class ShellOperation
{
    public const uint CopyFiles = 2, Delete = 3;
    public const ushort AllowUndo = 0x40;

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

    /// <returns>False when the user stopped it.</returns>
    public static bool Run(uint function, IReadOnlyCollection<string> paths, string? to, ushort flags, nint window = 0)
    {
        // The shell reads "*" and "?" as wildcards, and a relative path by the current folder. Neither may get here.
        foreach (var path in to is null ? paths : [.. paths, to])
            if (!Path.IsPathFullyQualified(path) || path.AsSpan().IndexOfAny("*?\0") >= 0) throw new IOException($"{path} cannot be {(function == Delete ? "deleted" : "copied")}");
        if (paths.Count == 0) return true;   // An empty list is no list to the shell.
        // A list of paths, each ending in a zero, the list ending in one more.
        fixed (char* from = string.Join('\0', paths) + "\0\0", target = to is null ? null : to + "\0\0")
        {
            var operation = new Operation { Window = window, Function = function, From = from, To = target, Flags = flags };
            int result = FileOperation(&operation);
            if (operation.Aborted != 0) return false;
            if (result == 0) return true;
            throw new IOException(result == 0x7C || paths.Any(p => p.Length >= 260) ? $"The path is too long for {(function == Delete ? "the Recycle Bin" : "Explorer")}"
                : result < 0x71 ? new Win32Exception(result).Message : $"Windows could not {(function == Delete ? "delete" : "copy")} it (code 0x{result:X})");
        }
    }

    /// <summary>Copies as Explorer does when files are dropped on a folder. Questions belong to the window.</summary>
    /// <returns>False when the user stopped it.</returns>
    public static Task<bool> CopyAsync(IReadOnlyCollection<string> paths, string folder, nint window)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Its windows need a thread of the kind that windows have, and ours must stay usable meanwhile.
        var thread = new Thread(() =>
        {
            try { result.SetResult(Run(CopyFiles, paths, folder, AllowUndo, window)); }
            catch (IOException e) { result.SetException(e); }
        }) { IsBackground = false, Name = "Copy" };   // Closing the app lets a copy finish.
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }
}
