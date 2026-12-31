using System.Globalization;

namespace MacSCP.App.Models;

/// <summary>How numbers look in the lists.</summary>
public static class Format
{
    /// <summary>"512 B", "4.2 KB", "118 MB". Three digits are enough to compare rows.</summary>
    public static string Size(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        int u = 0;
        while (bytes >= 999.5 && u < units.Length - 1) { bytes /= 1024; u++; }
        return bytes.ToString(u == 0 || bytes >= 99.95 ? "0" : bytes >= 9.995 ? "0.0" : "0.##", CultureInfo.CurrentCulture) + " " + units[u];
    }

    public static string Time(DateTimeOffset t) => t.Year < 1971 ? "" : t.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public static string Duration(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    /// <summary>"rwxr-xr-x", the way ls prints it, with s and t for the special bits.</summary>
    public static string Rights(int mode)
    {
        var c = new char[9];
        for (int i = 0; i < 9; i++) c[i] = (mode & (0x100 >> i)) != 0 ? "rwx"[i % 3] : '-';
        if ((mode & 0x800) != 0) c[2] = c[2] == 'x' ? 's' : 'S';
        if ((mode & 0x400) != 0) c[5] = c[5] == 'x' ? 's' : 'S';
        if ((mode & 0x200) != 0) c[8] = c[8] == 'x' ? 't' : 'T';
        return new(c);
    }

    public static string Count(int n, string one, string? many = null) => n == 1 ? $"1 {one}" : $"{n:N0} {many ?? one + "s"}";
}
