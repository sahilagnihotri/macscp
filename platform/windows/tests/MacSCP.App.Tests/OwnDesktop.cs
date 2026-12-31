using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MacSCP.App.Tests;

/// <summary>
/// Runs these tests again on a Windows desktop of their own that nobody sees. There the windows cannot take the focus from the
/// person at the PC, and what that person types cannot reach the tests. MACSCP_VISIBLE=1 keeps them on the normal desktop, for pictures.
/// </summary>
internal static class OwnDesktop
{
    private const string Mark = "MACSCP_OWN_DESKTOP";

    [ModuleInitializer]
    internal static void Start()
    {
        if (Environment.GetEnvironmentVariable(Mark) is not null || Environment.GetEnvironmentVariable("MACSCP_VISIBLE") == "1") return;
        Environment.SetEnvironmentVariable(Mark, "1");
        var name = "macscp-tests-" + Environment.ProcessId;
        var desktop = CreateDesktopW(name, 0, 0, 0, 0x10000000, 0);
        if (desktop == 0) throw new InvalidOperationException("No desktop for the tests: " + Marshal.GetLastPInvokeErrorMessage());
        var start = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = name, Flags = 0x100, Input = GetStdHandle(-10), Output = GetStdHandle(-11), Error = GetStdHandle(-12) };
        foreach (var h in new[] { start.Input, start.Output, start.Error }) SetHandleInformation(h, 1, 1);
        // Everything that is started goes away with us, also when we are stopped by force.
        var job = CreateJobObjectW(0, null);
        var limits = new byte[144];
        BitConverter.TryWriteBytes(limits.AsSpan(16), 0x2000);
        SetInformationJobObject(job, 9, limits, limits.Length);
        if (!CreateProcessW(null, Marshal.PtrToStringUni(GetCommandLineW())!.ToCharArray().Append('\0').ToArray(), 0, 0, true, 4, 0, null, ref start, out var child))
            throw new InvalidOperationException("The tests did not start: " + Marshal.GetLastPInvokeErrorMessage());
        AssignProcessToJobObject(job, child.Process);
        ResumeThread(child.Thread);
        // A dialog nobody answers holds up the UI thread, and then the tests' own time limit does not end the process.
        if (WaitForSingleObject(child.Process, 15 * 60_000) != 0) { Console.Error.WriteLine("The tests hang: stopped after 15 minutes."); Environment.Exit(99); }
        GetExitCodeProcess(child.Process, out int code);
        Environment.Exit(code);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size; public string? Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags; public short Show, Reserved2; public IntPtr Reserved3, Input, Output, Error;
    }
    private struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateProcessW(string? app, char[] line, IntPtr a, IntPtr b, bool inherit, int flags, IntPtr env, string? folder, ref StartupInfo start, out ProcessInfo child);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCommandLineW();
    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] private static extern bool SetHandleInformation(IntPtr handle, int mask, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObjectW(IntPtr security, string? name);
    [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int kind, byte[] info, int size);
    [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")] private static extern int ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] private static extern int WaitForSingleObject(IntPtr handle, int ms);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(IntPtr process, out int code);
}
