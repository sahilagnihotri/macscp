using System.IO;
using System.Text.Json;
using MacSCP.Core.Sites;

namespace MacSCP.App.Models;

/// <summary>Folders the user wants to come back to: one list for this PC and one for each server and user.</summary>
public sealed class Bookmarks(string file)
{
    public const string ThisPC = "This PC";
    public static string Place(Site site) => $"{site.Username}@{site.Host.ToLowerInvariant()}:{site.Port}";

    public IReadOnlyList<string> For(string place)
    {
        try { return Read().GetValueOrDefault(place) ?? []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }   // Toggle says it, before it would write over them.
    }

    /// <summary>Adds the folder, or takes it out when it is there.</summary>
    /// <exception cref="IOException">The file could not be written.</exception>
    public void Toggle(string place, string folder)
    {
        Dictionary<string, List<string>> all;
        try { all = Read(); }   // Again each time: another window may have changed it.
        catch (UnauthorizedAccessException e) { throw new IOException(e.Message, e); }
        var list = all.GetValueOrDefault(place) ?? [];
        if (!list.Remove(folder)) list.Add(folder);
        list.Sort(StringComparer.CurrentCultureIgnoreCase);
        all[place] = list;
        if (list.Count == 0) all.Remove(place);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var fresh = $"{file}.{Environment.ProcessId}.new";
        try { File.WriteAllText(fresh, JsonSerializer.Serialize(all, Options)); File.Move(fresh, file, overwrite: true); }
        catch (UnauthorizedAccessException e) { throw new IOException(e.Message, e); }
    }

    private Dictionary<string, List<string>> Read()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(file))?.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value.Where(f => f is not null).ToList()) ?? []; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return []; }
        catch (JsonException)
        {
            // Kept for whoever wants to repair it. The next change would write over it.
            try { File.Move(file, file + ".damaged", overwrite: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return [];
        }
    }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
