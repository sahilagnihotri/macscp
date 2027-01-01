using MacSCP.Core;
using MacSCP.Core.Tests;

namespace MacSCP.App.Tests;

/// <summary>A drag from the server when the list of files cannot be had. Explorer shows nothing then.</summary>
public sealed class DragOutRefusedTests(TestServer server) : MainTestBase(server), IClassFixture<TestServer>
{
    [Fact]
    public Task A_drag_that_brings_nothing_is_said_in_a_message_once() => WithAsync(async (m, _) =>
    {
        var path = m.Remote.Path;
        TestServer.Shell($"mkdir {path}/sub");
        await m.Remote.RefreshAsync();
        var offer = m.Offer([Row(m.Remote, "sub")])!;
        TestServer.Shell($"chmod 000 {path}");
        try { for (int i = 0; i < 2; i++) await Assert.ThrowsAsync<MacScpException>(() => offer.ListAsync()); }
        finally { TestServer.Shell($"chmod 755 {path}"); }
        await Ui.UntilAsync(() => _dialogs.Errors.Count > 0, "the message");
        Assert.Contains("Nothing was copied to the other program", _dialogs.Errors[0]);
        Assert.Contains("Permission denied", _dialogs.Errors[0]);
        Assert.StartsWith("Nothing was copied. Permission denied", m.Remote.Error);

        // Nobody is there to hear it after a disconnect.
        offer = m.Offer([Row(m.Remote, "sub")])!;
        await m.DisconnectAsync();
        await Assert.ThrowsAsync<MacScpException>(() => offer.ListAsync());
        await Task.Delay(200);
        Assert.Single(_dialogs.Errors);
    });
}
