using MacSCP.Core.Sftp;

namespace MacSCP.App.Models;

// Stopping a connection that is being made.
public sealed partial class MainModel
{
    private SftpSession? _before;   // What was open when the present attempt began.
    private string _folder = "";    // Where to return to, also when an attempt was stopped after the pane was emptied.

    /// <summary>The site a connection is being made to, or null.</summary>
    public string? ConnectingTo { get; private set => Set(ref field, value); }

    private CancellationTokenSource Begin(string site)
    {
        (_before, ConnectingTo, IsConnecting) = (_session, site, true);
        return _connecting = new();
    }

    private void End() => (_connecting, _before, ConnectingTo, IsConnecting) = (null, null, null, false);

    /// <summary>Stops at once, even when the server never answers. A first login leaves nothing behind. After a lost connection the queue and the offer to reconnect stay.</summary>
    public async Task CancelConnectingAsync()
    {
        if (_connecting is not { } attempt || attempt.IsCancellationRequested) return;
        bool again = _before is not null, entered = _session is not null && _session != _before;   // Entered: logged in, and only the folder is still missing.
        attempt.Cancel();
        if (!entered) return;
        if (!again) { await DisconnectAsync(); return; }
        IsLost = true;
        await _session!.DisposeAsync();
    }
}
