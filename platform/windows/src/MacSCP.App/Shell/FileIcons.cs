using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using MacSCP.App.Models;

namespace MacSCP.App.Shell;

/// <summary>The small icons Explorer uses, by file type. The files themselves are not opened, so it works for the server too.</summary>
public static unsafe partial class FileIcons
{
    private const uint IconFlag = 0x100, Small = 0x1, ByAttributes = 0x10, FolderAttribute = 0x10, FileAttribute = 0x80;
    private static readonly ConcurrentDictionary<string, BitmapSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential)]
    private struct Info { public nint Icon; public int Index; public uint Attributes; public fixed char Name[260], Type[80]; }

    [LibraryImport("shell32.dll", EntryPoint = "SHGetFileInfoW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetFileInfo(string path, uint attributes, Info* info, uint size, uint flags);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyIcon(nint icon);

    public static BitmapSource? For(Row row)
    {
        bool folder = row.Entry.IsDirectory;
        var extension = folder ? "" : Path.GetExtension(row.Name);
        // Only plain extensions go to the shell. A server chooses these names.
        if (extension.Length > 12 || extension.Skip(1).Any(c => !char.IsAsciiLetterOrDigit(c))) extension = "";
        return Cache.GetOrAdd(folder ? "/" : extension, _ => Load(folder ? "folder" : "file" + extension, folder ? FolderAttribute : FileAttribute));
    }

    private static BitmapSource? Load(string name, uint attributes)
    {
        Info info = default;
        if (GetFileInfo(name, attributes, &info, (uint)sizeof(Info), IconFlag | Small | ByAttributes) == 0 || info.Icon == 0) return null;
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        finally { DestroyIcon(info.Icon); }
    }
}

/// <summary>Row to icon, for the lists.</summary>
public sealed class IconConverter : System.Windows.Data.IValueConverter
{
    public object? Convert(object value, Type t, object p, System.Globalization.CultureInfo c) => value is Row r ? FileIcons.For(r) : null;
    public object ConvertBack(object value, Type t, object p, System.Globalization.CultureInfo c) => throw new NotSupportedException();
}
