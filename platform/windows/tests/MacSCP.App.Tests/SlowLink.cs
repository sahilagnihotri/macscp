using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace MacSCP.App.Tests;

/// <summary>
/// A slow line to the test server, also for scripts/test-installer.ps1, which compiles this file by itself: a port on this PC that passes on what it gets, so many bytes a second.
/// So a transfer lasts as long as a test needs, and the server that others use too is not touched.
/// </summary>
public sealed class SlowLink : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly int _to;
    /// <summary>For each connection and direction.</summary>
    public volatile int BytesPerSecond;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public SlowLink(int to, int bytesPerSecond)
    {
        (_to, BytesPerSecond) = (to, bytesPerSecond);
        _listener.Start();
        _ = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var near = await _listener.AcceptTcpClientAsync();
                var far = new TcpClient();
                await far.ConnectAsync(IPAddress.Loopback, _to);
                _ = PassAsync(near, far);
                _ = PassAsync(far, near);
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    private async Task PassAsync(TcpClient from, TcpClient to)
    {
        var buffer = new byte[16384];
        try
        {
            for (int n; (n = await from.GetStream().ReadAsync(buffer)) > 0;)
            {
                await to.GetStream().WriteAsync(buffer.AsMemory(0, n));
                if (n > 1000) await Task.Delay(TimeSpan.FromSeconds((double)n / BytesPerSecond));   // Not for the small answers of the server.
            }
        }
        catch (Exception e) when (e is System.IO.IOException or ObjectDisposedException or InvalidOperationException) { }
        from.Dispose(); to.Dispose();
    }

    public void Dispose() => _listener.Stop();
}
