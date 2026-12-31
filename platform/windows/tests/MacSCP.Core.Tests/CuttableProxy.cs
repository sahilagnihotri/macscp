using System.Net;
using System.Net.Sockets;

namespace MacSCP.Core.Tests;

/// <summary>Forwards to the test server until told to cut or to freeze every connection through it.</summary>
public sealed class CuttableProxy : IDisposable
{
    private readonly TcpListener _listener;
    private readonly List<TcpClient> _clients = [];
    private volatile bool _frozen;
    private readonly int _delay;
    public int Port { get; }
    public int Connections { get; private set; }

    /// <param name="delay">Milliseconds everything the client sends is held back.</param>
    public CuttableProxy(int delay = 0, int port = 0)
    {
        _listener = new(IPAddress.Loopback, port);
        _delay = delay;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var a = await _listener.AcceptTcpClientAsync();
                var b = new TcpClient();
                try { await b.ConnectAsync(TestServer.Host, TestServer.Port); }
                catch (SocketException) { a.Close(); b.Close(); continue; }   // This one is refused, the next one gets its chance.
                lock (_clients) { _clients.Add(a); _clients.Add(b); Connections++; }
                _ = PumpAsync(a, b, _delay); _ = PumpAsync(b, a, 0);
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    private async Task PumpAsync(TcpClient from, TcpClient to, int delay)
    {
        var buffer = new byte[65536];
        try
        {
            int n;
            while ((n = await from.GetStream().ReadAsync(buffer)) > 0)
            {
                while (_frozen) await Task.Delay(20);
                if (delay > 0) await Task.Delay(delay);
                await to.GetStream().WriteAsync(buffer.AsMemory(0, n));
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        from.Close(); to.Close();
    }

    public void Freeze() => _frozen = true;
    public void Cut() { lock (_clients) { foreach (var c in _clients) c.Close(); _clients.Clear(); } }
    public void Dispose() { _listener.Stop(); Cut(); _frozen = false; }
}
