using System.Windows;
using System.Windows.Controls;
using MacSCP.App.Views;
using MacSCP.Core.Tests;
using MacSCP.Core.Transfers;

namespace MacSCP.App.Tests;

public sealed partial class ServerWindowTests
{
    [Fact]
    public Task A_drop_goes_to_what_is_under_the_pointer_and_not_to_what_the_last_move_saw() => WindowTests.WithAsync(New("drop"), async (w, _, _) =>
    {
        var files = New("drop-files");
        File.WriteAllText(Path.Combine(files, "a.txt"), "a"); File.WriteAllText(Path.Combine(files, "b.txt"), "b"); File.WriteAllText(Path.Combine(files, "c.txt"), "c");
        TestServer.Shell($"mkdir {server.Remote}/first {server.Remote}/second");
        await ConnectAsync(w, files);
        var m = w.Current.Model;
        await m.Local.RefreshAsync();
        var list = (ListView)w.Current.RemoteView.FindName("List");
        ListViewItem? At(string name) => m.Remote.Rows.FirstOrDefault(r => r.Name == name) is { } r ? (ListViewItem?)list.ItemContainerGenerator.ContainerFromItem(r) : null;
        await Ui.UntilAsync(() => At("second") is not null, "the folders");
        var beside = new DataObject("MacSCP.Pane", m.Local);
        async Task DropAsync(string name, UIElement on)
        {
            ((ListView)w.Current.LocalView.FindName("List")).SelectedItem = m.Local.Rows.Single(r => r.Name == name);
            int before = m.Transfers.Rows.Count;
            Drag(on, DragDrop.DropEvent, beside);
            await Ui.UntilAsync(() => m.Transfers.Rows.Count > before && m.Transfers.Rows.All(r => r.Job.State == TransferState.Done), name);
        }
        await DropAsync("a.txt", At("first")!);   // No move before it.
        Drag(At("first")!, DragDrop.DragOverEvent, beside);
        await DropAsync("b.txt", At("second")!);
        Assert.False(PaneView.GetIsDropTarget(At("first")!) || PaneView.GetIsDropTarget(At("second")!));
        Drag(At("first")!, DragDrop.DragOverEvent, beside);
        await DropAsync("c.txt", list);
        Assert.Equal("c.txt first/a.txt second/b.txt", TestServer.Shell($"cd {server.Remote} && echo $(find c.txt first second -name '?.txt' | sort)"));
    });
}
