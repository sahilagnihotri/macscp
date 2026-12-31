using System.Diagnostics;
using Microsoft.Win32;

namespace MacSCP.Core.Editing;

/// <param name="Program">The full path of the program.</param>
public sealed record Editor(string Name, string Program);

public static class Editors
{
    /// <summary>The known editors of this PC, the best one first. Notepad is always there.</summary>
    public static IReadOnlyList<Editor> Find() => Find(Folder, File.Exists, AppPath);

    internal static IReadOnlyList<Editor> Find(Func<Environment.SpecialFolder, string> folder, Func<string, bool> exists, Func<string, string?> appPath)
    {
        string user = Path.Combine(folder(Environment.SpecialFolder.LocalApplicationData), "Programs"), all = folder(Environment.SpecialFolder.ProgramFiles), old = folder(Environment.SpecialFolder.ProgramFilesX86);
        var result = new List<Editor>();
        void Add(string name, params string?[] places)
        {
            if (places.FirstOrDefault(p => p is not null && Path.IsPathFullyQualified(p) && exists(p)) is { } found) result.Add(new(name, found));
        }
        Add("Visual Studio Code", Path.Combine(user, @"Microsoft VS Code\Code.exe"), Path.Combine(all, @"Microsoft VS Code\Code.exe"), appPath("Code.exe"));
        Add("Visual Studio Code Insiders", Path.Combine(user, @"Microsoft VS Code Insiders\Code - Insiders.exe"), Path.Combine(all, @"Microsoft VS Code Insiders\Code - Insiders.exe"));
        Add("Notepad++", Path.Combine(all, @"Notepad++\notepad++.exe"), Path.Combine(old, @"Notepad++\notepad++.exe"), appPath("notepad++.exe"));
        Add("Sublime Text", Path.Combine(all, @"Sublime Text\sublime_text.exe"), Path.Combine(all, @"Sublime Text 3\sublime_text.exe"));
        // Visual Studio is left out: it loads a project file instead of showing it, and loading one can run what is in it.
        Add("Notepad", Path.Combine(folder(Environment.SpecialFolder.System), "notepad.exe"));
        return result;
    }

    private static string Folder(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

    private static string? AppPath(string program)
    {
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            using (var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + program))
                if (key?.GetValue(null) is string s) return s.Trim('"');
        return null;
    }

    /// <summary>
    /// How an editor is started. The file is always an argument of the chosen program and never started itself: opening
    /// a script or program from a server "as Windows would" runs it.
    /// </summary>
    internal static ProcessStartInfo StartInfo(string program, string file)
    {
        if (!Path.IsPathFullyQualified(program) || !program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) throw MacScpException.Local($"{program} is not a program that can be used as an editor");
        if (!Path.IsPathFullyQualified(file)) throw MacScpException.Local($"{file} is not a full path");
        var info = new ProcessStartInfo(program) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(program)! };
        info.ArgumentList.Add(file);
        info.Environment.Remove("ELECTRON_RUN_AS_NODE");   // Set in the terminal of VS Code. With it VS Code would run the file as a script.
        return info;
    }

    public static void Start(string program, string file)
    {
        try { using var p = Process.Start(StartInfo(program, file)); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { throw MacScpException.Local($"Cannot start {program}: {e.Message}", e); }
    }
}
