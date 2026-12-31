using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

/// <summary>
/// Runs programs on a Windows desktop that nobody sees, for scripts/test-installer.ps1. The installer and the app must share one:
/// the installer asks the app to close through its window. Everything started here ends with this process.
/// </summary>
public sealed class HiddenDesktop : IDisposable
{
    private readonly string _name = "macscp-installer-" + Environment.ProcessId;
    private readonly IntPtr _desktop, _job;

    public HiddenDesktop()
    {
        _desktop = CreateDesktopW(_name, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
        if (_desktop == IntPtr.Zero) throw new Win32Exception();
        _job = CreateJobObjectW(IntPtr.Zero, null);
        var limits = new byte[144];
        BitConverter.TryWriteBytes(limits.AsSpan(16), 0x2000);   // Ends the processes when the last handle to the job goes.
        if (!SetInformationJobObject(_job, 9, limits, limits.Length)) throw new Win32Exception();
    }

    public Process Start(string exe, string arguments)
    {
        var start = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = _name };
        if (!CreateProcessW(null, ("\"" + exe + "\" " + arguments + "\0").ToCharArray(), IntPtr.Zero, IntPtr.Zero, false, 4, IntPtr.Zero, null, ref start, out var child))
            throw new Win32Exception();
        AssignProcessToJobObject(_job, child.Process);
        var process = Process.GetProcessById(child.ProcessId);
        _ = process.SafeHandle;   // Opened now, so that the exit code can still be read later.
        ResumeThread(child.Thread);
        CloseHandle(child.Thread); CloseHandle(child.Process);
        return process;
    }

    /// <summary>Runs a program to its end and returns its exit code. Fails after the time limit, and then ends the program.</summary>
    public int Run(string exe, string arguments, int seconds)
    {
        using var process = Start(exe, arguments);
        if (process.WaitForExit(seconds * 1000)) return process.ExitCode;
        var seen = string.Join(" | ", Titles());
        process.Kill(true);
        throw new TimeoutException($"{exe} did not end within {seconds} s. Windows: {seen}");
    }

    /// <summary>Waits until the process shows a window with a title. Returns the milliseconds since the process started.</summary>
    public double WaitForWindow(Process process, int seconds)
    {
        for (var end = DateTime.Now.AddSeconds(seconds); DateTime.Now < end; Thread.Sleep(2))
        {
            if (process.HasExited) throw new InvalidOperationException($"The app ended with {process.ExitCode} before it showed a window.");
            bool found = false;
            EnumDesktopWindows(_desktop, (w, _) =>
            {
                GetWindowThreadProcessId(w, out int id);
                if (id == process.Id && IsWindowVisible(w) && GetWindowTextLengthW(w) > 0) found = true;
                return !found;
            }, IntPtr.Zero);
            if (found) return (DateTime.Now - process.StartTime).TotalMilliseconds;
        }
        throw new TimeoutException("The app showed no window.");
    }

    private List<string> Titles()
    {
        var all = new List<string>();
        EnumDesktopWindows(_desktop, (w, _) =>
        {
            var text = new StringBuilder(300);
            if (IsWindowVisible(w) && GetWindowTextW(w, text, 300) > 0) all.Add(text.ToString());
            return true;
        }, IntPtr.Zero);
        return all;
    }

    public void Dispose() { CloseHandle(_job); CloseDesktop(_desktop); }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size; public string Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags; public short Show, Reserved2; public IntPtr Reserved3, Input, Output, Error;
    }
    private struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId, ThreadId; }
    private delegate bool WindowCallback(IntPtr window, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr security);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern bool EnumDesktopWindows(IntPtr desktop, WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr window, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateProcessW(string app, char[] line, IntPtr a, IntPtr b, bool inherit, int flags, IntPtr env, string folder, ref StartupInfo start, out ProcessInfo child);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObjectW(IntPtr security, string name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int kind, byte[] info, int size);
    [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")] private static extern int ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
