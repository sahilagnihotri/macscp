namespace MacSCP.Core.Files;

/// <summary>
/// Names a server may hold but Windows cannot. Writing "a:b" would create an alternate data stream, "CON" would
/// open a device, "x." would become "x" and "a\b" another folder. They are refused, never altered silently.
/// </summary>
public static class WindowsNames
{
    // A finished file is written under this name plus the part suffix first, and NTFS allows 255 characters.
    internal static readonly int MaxLength = 255 - Sftp.SftpSession.PartSuffix.Length;

    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>Why Windows cannot hold a file with this name, or null when it can.</summary>
    public static string? Problem(string name)
    {
        if (name.Length == 0 || name is "." or "..") return "the name is not a file name";
        foreach (char c in name)
        {
            if (c < ' ') return "the name contains a control character, which Windows does not allow";
            if ("<>:\"/\\|?*".Contains(c)) return $"the name contains \"{c}\", which Windows does not allow";
        }
        if (name[^1] is '.' or ' ') return "the name ends with a dot or a space, which Windows removes";
        if (Devices.Contains(name.Split('.')[0].TrimEnd(' '))) return "the name is reserved by Windows for a device";
        if (name.Length > MaxLength) return "the name is too long for Windows";
        return null;
    }
}
