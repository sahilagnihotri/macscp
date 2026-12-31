using System.Collections.ObjectModel;
using System.IO;
using MacSCP.Core.Editing;
using MacSCP.Core.Files;

namespace MacSCP.App.Models;

/// <summary>A copy that an earlier run left behind.</summary>
public sealed class LeftoverRow(Leftover copy)
{
    internal Leftover Copy { get; } = copy;
    public string Name => Copy.Name;
    public string Folder => Copy.Folder;
    public string From => Copy.Origin is { } o ? $"{Copy.RemotePath} on {o.User}@{o.Host}" + (o.Port == 22 ? "" : $":{o.Port}") : "It is not known which server this came from";
    public string Changed => "Last saved " + Format.Time(Copy.Modified);
    public override string ToString() => $"{Name}. {From}. {Changed}";
}

/// <summary>The copies of earlier runs that may hold changes the server does not have. What is not deleted is kept.</summary>
public sealed class LeftoversModel(IEnumerable<Leftover> copies, ILocalRemover remover, Action<string> show) : IDisposable
{
    public ObservableCollection<LeftoverRow> Rows { get; } = [.. copies.Select(c => new LeftoverRow(c))];

    public void ShowFolder(LeftoverRow row, IDialogs dialogs)
    {
        try { show(row.Folder); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { dialogs.Error("Cannot open the folder", e.Message); }
    }

    public void Delete(LeftoverRow row, IDialogs dialogs)
    {
        if (!dialogs.Confirm($"Delete your copy of \"{row.Name}\"?", "It may hold changes that the server does not have. It goes to the Recycle Bin.", "Delete", danger: true)) return;
        try
        {
            if (Directory.Exists(row.Folder))
            {
                if (row.Copy.HoldsLinks) throw new IOException($"{row.Folder} holds a link to another place. Look at it in Explorer and delete it there.");
                remover.RemoveTree(row.Folder);
            }
            row.Copy.Gone();
            Rows.Remove(row);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { dialogs.Error($"\"{row.Name}\" was not deleted", e.Message); }
    }

    /// <summary>The user has seen them all. Nobody asks about the rest again.</summary>
    internal void KeepRest() { foreach (var row in Rows) row.Copy.Keep(); }

    public void Dispose() { foreach (var row in Rows) row.Copy.Dispose(); }
}
