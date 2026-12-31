using System.Windows.Controls;
using MacSCP.App.Models;

namespace MacSCP.App.Views;

/// <summary>A list that selects many rows in one step. Added one by one, each row would count the whole selection again.</summary>
public sealed class FileList : ListView
{
    public void SelectOnly(IEnumerable<Row> rows) => SetSelectedItems(rows);
}
