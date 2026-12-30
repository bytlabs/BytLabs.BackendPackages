using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace BytLabs.DataAccess.Cassandra.Test;

/// <summary>
/// A local port in front of the container: closed until started, and able to go silent or to drop its
/// connections, as a server that is down, stuck or restarted would.
/// </summary>
public sealed class TcpRelay(string targetHost, int targetPort) : IDisposable
{
    private readonly ConcurrentDictionary<TcpClient, bool> _clients = new();
    private TcpListener? _listener;
    private volatile bool _silent;

    /// <summary>The local port, the same for the whole life of the relay.</summary>
    public int Port { get; } = FreePort();

    /// <summary>Connections that are open now.</summary>
    public int Open => _clients.Count;

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start();
        _ = AcceptAsync(_listener);
    }

    /// <summary>Keeps every connection open, and throws away what is sent.</summary>
    public void GoSilent() => _silent = true;

    /// <summary>How long every answer of the server is held back.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>Closes the port and drops every connection.</summary>
    public void Stop()
    {
        _listener?.Stop();
        _listener = null;
        foreach (var client in _clients.Keys)
            client.Dispose();
    }

    public void Dispose() => Stop();

    private async Task AcceptAsync(TcpListener listener)
    {
        try
        {
            while (true)
                _ = RelayAsync(await listener.AcceptTcpClientAsync());
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // Stopped.
        }
    }

    private async Task RelayAsync(TcpClient client)
    {
        _clients[client] = true;
        using var server = new TcpClient();
        try
        {
            await server.ConnectAsync(targetHost, targetPort);
            // Either side closing ends both.
            await Task.WhenAny(CopyAsync(client, server, () => TimeSpan.Zero), CopyAsync(server, client, () => Delay));
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // Dropped.
        }
        finally
        {
            client.Dispose();
            _clients.TryRemove(client, out _);
        }
    }

    private async Task CopyAsync(TcpClient from, TcpClient to, Func<TimeSpan> delay)
    {
        try
        {
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await from.GetStream().ReadAsync(buffer)) > 0)
            {
                await Task.Delay(delay());
                if (!_silent)
                    await to.GetStream().WriteAsync(buffer.AsMemory(0, read));
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // Dropped.
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
